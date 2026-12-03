using System.Text.Json;

namespace EraTW.Content;

public static class GitGud
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = new Uri("https://gitgud.io/api/v4/projects/20820/repository/"),
        MaxResponseContentBufferSize = 64 * 1024,
        Timeout = TimeSpan.FromSeconds(30)
    };

    static GitGud() => Client.DefaultRequestHeaders.UserAgent.ParseAdd("EraTW-Android/1.0");

    public static async Task<string> GetHeadAsync(CancellationToken cancellationToken)
    {
        using var response = await Client.GetAsync("branches/anon-tw_eng-modding", cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        if (json.RootElement.TryGetProperty("commit", out var commit) &&
            commit.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
            GameContentStore.IsRevision(id.GetString()))
        {
            return id.GetString()!.ToLowerInvariant();
        }
        throw new InvalidDataException("GitGud did not return a valid branch revision.");
    }

    public static async Task<InstalledGame> InstallAsync(
        GameContentStore store, string revision, IProgress<long> progress, CancellationToken cancellationToken)
    {
        if (!GameContentStore.IsRevision(revision))
            throw new ArgumentException("Expected a Git commit ID.", nameof(revision));
        using var response = await Client.GetAsync($"archive.zip?sha={revision}",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new IOException("GitGud did not return a complete ZIP file.");
        await using var archive = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await store.InstallAsync(archive, revision, progress, cancellationToken);
    }
}
