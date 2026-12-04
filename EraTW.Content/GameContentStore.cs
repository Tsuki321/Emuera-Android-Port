using System.Buffers;
using System.IO.Compression;

namespace EraTW.Content;

public sealed record InstalledGame(string Revision, string Directory);

public sealed class GameContentStore(string storage)
{
    private const int BufferSize = 64 * 1024;
    private const long MaxDownload = 1024L * 1024 * 1024;
    private const long MaxExpanded = 2 * MaxDownload;
    private const long ProgressInterval = 4L * 1024 * 1024;
    private const int MaxEntries = 30_000;

    private static readonly Dictionary<string, string> RuntimeDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["csv"] = "CSV", ["erb"] = "ERB", ["resources"] = "resources", ["sound"] = "sound",
        ["font"] = "font", ["dat"] = "dat", ["bgm"] = "bgm"
    };

    private static readonly HashSet<string> DesktopExecutables = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".dll", ".bat", ".cmd", ".com", ".msi", ".ps1", ".so", ".jar", ".apk" };

    private readonly SemaphoreSlim installer = new(1);
    private readonly HashSet<string> playedThisProcess = new(StringComparer.OrdinalIgnoreCase);
    private string Pointer => Path.Combine(storage, "current");

    public InstalledGame? Installed
    {
        get
        {
            if (!File.Exists(Pointer))
                return null;
            string revision = File.ReadAllText(Pointer).Trim();
            if (!IsRevision(revision))
                return null;
            string directory = Path.Combine(storage, revision);
            return Directory.Exists(directory) ? new InstalledGame(revision, directory) : null;
        }
    }

    // An interpreter session can outlive the launcher activity that started it.
    public InstalledGame? OpenForPlay()
    {
        lock (playedThisProcess)
        {
            var current = Installed;
            if (current != null)
                playedThisProcess.Add(current.Revision);
            return current;
        }
    }

    public async Task<InstalledGame> InstallAsync(
        Stream input, string? expectedRevision, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        await installer.WaitAsync(cancellationToken);
        string work = Path.Combine(storage, "installing");
        try
        {
            var previous = Installed;
            if (previous != null && previous.Revision == expectedRevision)
                return previous;
            Directory.CreateDirectory(storage);
            DeleteStaging(work);
            Directory.CreateDirectory(work);
            string zip = Path.Combine(work, "game.zip");
            await using (var file = File.Create(zip))
                await CopyAsync(input, file, MaxDownload, progress, cancellationToken);

            string extracted = Path.Combine(work, "game");
            Directory.CreateDirectory(extracted);
            string revision = await ExtractAsync(zip, extracted, expectedRevision, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            string target = Path.Combine(storage, revision);
            if (!Directory.Exists(target))
                Directory.Move(extracted, target);

            string nextPointer = Path.Combine(work, "current");
            File.WriteAllText(nextPointer, revision);
            File.Move(nextPointer, Pointer, overwrite: true);
            Prune(revision, previous?.Revision);
            return new InstalledGame(revision, target);
        }
        finally
        {
            DeleteStaging(work);
            installer.Release();
        }
    }

    public static bool IsRevision(string? value) =>
        value?.Length == 40 && value.All(char.IsAsciiHexDigit);

    private static async Task<string> ExtractAsync(
        string zip, string target, string? expectedRevision, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(zip);
        string revision = archive.Comment.Trim().ToLowerInvariant();
        if (!IsRevision(revision) || (expectedRevision != null && revision != expectedRevision))
            throw new InvalidDataException("The ZIP does not match the expected GitGud revision.");
        if (archive.Entries.Count > MaxEntries)
            throw new InvalidDataException("The ZIP contains too many files.");

        string? archiveRoot = null;
        long remaining = MaxExpanded;
        bool hasGameBase = false;
        bool hasScripts = false;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] parts = entry.FullName.TrimEnd('/').Split('/');
            if (parts.Any(part => part is "" or "." or ".." || part.Contains('\\') ||
                                 part.Contains(':') || part.Contains('\0')))
                throw new InvalidDataException("The ZIP contains an unsafe path.");
            archiveRoot ??= parts[0];
            if (!archiveRoot.StartsWith("anon-tw-", StringComparison.Ordinal) || archiveRoot != parts[0])
                throw new InvalidDataException("Choose an AnonTW ZIP downloaded from GitGud.");
            if (parts.Length < 2 || entry.Name.Length == 0)
                continue;
            if (parts.Length == 2 && parts[1].Equals("macro.txt", StringComparison.OrdinalIgnoreCase))
                parts[1] = "macro.txt";
            else if (parts.Length >= 3 && RuntimeDirectories.TryGetValue(parts[1], out var canonical))
                parts[1] = canonical;
            else
                continue;
            if (DesktopExecutables.Contains(Path.GetExtension(parts[^1])))
                continue;
            if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000)
                throw new InvalidDataException("The ZIP contains a symbolic link.");

            string relative = Path.Combine(parts[1..]);
            if (!paths.Add(relative) || entry.Length < 0 || entry.Length > remaining)
                throw new InvalidDataException("The ZIP contains repeated paths or exceeds the extraction limit.");
            string destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var source = entry.Open();
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long copied = await CopyAsync(source, output, entry.Length, null, cancellationToken);
            if (copied != entry.Length)
                throw new InvalidDataException("The ZIP has an incomplete file.");
            remaining -= copied;
            hasGameBase |= parts.Length == 3 && parts[1] == "CSV" &&
                           parts[2].Equals("GameBase.csv", StringComparison.OrdinalIgnoreCase) && copied > 0;
            hasScripts |= parts[1] == "ERB" && entry.Name.EndsWith(".erb", StringComparison.OrdinalIgnoreCase) && copied > 0;
        }
        if (!hasGameBase || !hasScripts)
            throw new InvalidDataException("The ZIP is missing the EraTW game data or scripts.");
        return revision;
    }

    private static async Task<long> CopyAsync(
        Stream source, Stream output, long limit, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long total = 0;
            long nextReport = ProgressInterval;
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken)) > 0)
            {
                total += count;
                if (total > limit)
                    throw new InvalidDataException("The ZIP exceeds the allowed size.");
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                if (total >= nextReport)
                {
                    progress?.Report(total);
                    nextReport = total + ProgressInterval;
                }
            }
            return total;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private void Prune(string current, string? previous)
    {
        // Keep the prior install and any revision a live Android session may still use.
        lock (playedThisProcess)
        {
            foreach (string directory in Directory.EnumerateDirectories(storage))
            {
                string revision = Path.GetFileName(directory);
                if (IsRevision(revision) && revision != current && revision != previous &&
                    !playedThisProcess.Contains(revision))
                    DeleteStaging(directory);
            }
        }
    }

    private static void DeleteStaging(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
