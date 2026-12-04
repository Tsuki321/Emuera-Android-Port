using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using Emuera.Android.Platform;
using EraTW.Content;
using OperationCanceledException = System.OperationCanceledException;

namespace Emuera.Android;

[Activity(Name = "io.github.tsuki321.eratw.MainActivity", Label = "EraTW",
          MainLauncher = true, Exported = true, Theme = "@style/AppTheme",
          ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize |
              ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : ImmersiveActivity
{
    private const int PickZip = 1001;
    private static GameContentStore? store;
    private static long? lastAutomaticCheck;
    private readonly CancellationTokenSource lifetime = new();
    private bool busy;
    private TextView status = null!;
    private Button play = null!;
    private Button update = null!;
    private Button import = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        CrashLogger.Initialize(this);
        store ??= new GameContentStore(Path.Combine(NoBackupFilesDir!.AbsolutePath, "content"));

        int padding = (int)(24 * Resources!.DisplayMetrics!.Density);
        var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        layout.SetPadding(padding, padding, padding, padding);
        layout.AddView(new TextView(this) { Text = "EraTW", TextSize = 32 });
        layout.AddView(new TextView(this) { Text = "AnonTW English Modding. Contains adult content." });
        status = new TextView(this) { TextSize = 16 };
        status.SetPadding(0, padding, 0, padding);
        layout.AddView(status);
        play = new Button(this) { Text = "Play" };
        play.Click += (_, _) => LaunchGame();
        layout.AddView(play);
        update = new Button(this) { Text = "Check GitGud now" };
        update.Click += async (_, _) => await CheckForUpdate();
        layout.AddView(update);
        import = new Button(this) { Text = "Import GitGud ZIP" };
        import.Click += (_, _) =>
        {
            var picker = new Intent(Intent.ActionOpenDocument);
            picker.AddCategory(Intent.CategoryOpenable);
            picker.SetType("application/zip");
            StartActivityForResult(picker, PickZip);
        };
        layout.AddView(import);
        var scroll = new ScrollView(this);
        scroll.AddView(layout);
        SetImmersiveContentView(scroll);
        UpdateControls();
    }

    protected override void OnResume()
    {
        base.OnResume();
        long now = SystemClock.ElapsedRealtime();
        if (busy || store!.Installed == null ||
            (lastAutomaticCheck is long previous && now - previous < 60_000))
            return;
        lastAutomaticCheck = now;
        _ = CheckForUpdate();
    }

    private async Task CheckForUpdate() => await RunOperation("Checking GitGud…", async token =>
    {
        string head = await GitGud.GetHeadAsync(token);
        if (store!.Installed?.Revision == head)
            return;
        status.Text = "Downloading game files from GitGud…";
        var progress = DownloadProgress("Downloading");
        await Task.Run(() => GitGud.InstallAsync(store, head, progress, token), token);
    });

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != PickZip || resultCode != Result.Ok || data?.Data is not { } uri)
            return;
        _ = RunOperation("Reading ZIP…", async token =>
        {
            var progress = DownloadProgress("Reading");
            await Task.Run(async () =>
            {
                using var input = ContentResolver!.OpenInputStream(uri) ??
                    throw new IOException("Android could not open the ZIP.");
                await store!.InstallAsync(input, null, progress, token);
            }, token);
        });
    }

    private async Task RunOperation(string initialStatus, Func<CancellationToken, Task> operation)
    {
        if (busy) return;
        busy = true;
        UpdateControls(initialStatus);
        string? message = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        try { await operation(timeout.Token); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or
                                   System.Text.Json.JsonException or OperationCanceledException or
                                   UnauthorizedAccessException or Java.IO.IOException or Java.Lang.SecurityException)
        {
            message = (ex switch
            {
                OperationCanceledException => "The install or update timed out.",
                HttpRequestException => "GitGud is unavailable. Try again or import the ZIP.",
                InvalidDataException => ex.Message,
                _ => "Could not read or save the game files. Check available storage and try again."
            });
        }
        finally
        {
            busy = false;
            if (!lifetime.IsCancellationRequested) UpdateControls(message);
        }
    }

    private IProgress<long> DownloadProgress(string action) => new Progress<long>(bytes =>
    {
        if (busy && !lifetime.IsCancellationRequested)
            status.Text = $"{action} {bytes / (1024 * 1024):N0} MiB…";
    });

    private void UpdateControls(string? message = null)
    {
        var current = store!.Installed;
        play.Enabled = current != null;
        update.Text = current == null ? "Download from GitGud" : "Check GitGud now";
        update.Enabled = !busy;
        import.Enabled = !busy;
        string installed = current == null ? "Choose how to install the game." : $"Installed · {current.Revision[..10]}";
        status.Text = message == null ? installed : $"{message}\n{installed}";
    }

    private void LaunchGame()
    {
        if (store!.OpenForPlay() is not { } game) return;
        var intent = new Intent(this, typeof(GameActivity));
        intent.PutExtra("GAME_ROOT", game.Directory);
        StartActivity(intent);
    }

    protected override void OnDestroy()
    {
        lifetime.Cancel();
        base.OnDestroy();
    }
}
