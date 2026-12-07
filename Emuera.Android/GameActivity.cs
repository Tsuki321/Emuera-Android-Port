using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using MinorShift.Emuera;
using MinorShift.Emuera.GameView;
using Emuera.Android.Platform;
using Emuera.Android.Views;
using SkiaSharp;

namespace Emuera.Android;

/// <summary>
/// Activity that runs the ERA game engine. Receives the game root path from MainActivity.
/// Creates the SkiaSharp surface, registers platform services, and boots the engine on a background thread.
/// </summary>
[Activity(Label = "Game", Theme = "@style/AppTheme.GameActivity", WindowSoftInputMode = SoftInput.AdjustResize,
          ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize |
              ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.KeyboardHidden)]
public class GameActivity : ImmersiveActivity
{
    private const string ControlsVisiblePreference = "controls_visible";
    private const string NumpadVisiblePreference = "numpad_visible";
    private const string ZoomScalePreference = "zoom_scale";
    private const string TextWrapPreference = "text_wrap_enabled";

    private MinorShift.Emuera.Platform.EngineDispatcher? _dispatcher;
    private EmueraConsole? _console;
    private volatile bool _closing;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        CrashLogger.Initialize(this);

        string? gameRoot = Intent?.GetStringExtra("GAME_ROOT");
        if (string.IsNullOrEmpty(gameRoot))
        {
            Finish();
            return;
        }

        CrashLogger.SetGameRootPath(gameRoot);
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        var surfaceView = new GameSurfaceView(this);
        var host = new AndroidConsoleHost(surfaceView);

        var rootLayout = new LinearLayout(this)
        {
            Orientation = global::Android.Widget.Orientation.Vertical,
        };

        var surfaceParams = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, 0, 1f);
        rootLayout.AddView(surfaceView, surfaceParams);

        var preferences = GetPreferences(FileCreationMode.Private)!;
        float savedZoom = preferences.GetFloat(ZoomScalePreference, 1.0f);
        bool savedWrap = preferences.GetBoolean(TextWrapPreference, true);
        surfaceView.ConfigureInitialViewSettings(savedZoom, savedWrap);

        var inputBar = new InputBarView(this);
        inputBar.UpdateViewSettings(surfaceView.Zoom, surfaceView.TextWrapEnabled);
        inputBar.SetNumpadVisible(preferences.GetBoolean(NumpadVisiblePreference, false));

        host.ShowKeyboardAction = () => inputBar.RequestFocusForInput();

        inputBar.ToggleRightClickModeFunc = () =>
        {
            bool active = surfaceView.ToggleRightClickMode();
            inputBar.UpdateRightClickButtonVisual(active);
            return active;
        };
        inputBar.ZoomInAction = () => surfaceView.ZoomIn();
        inputBar.ZoomOutAction = () => surfaceView.ZoomOut();
        inputBar.ResetZoomAction = () => surfaceView.ResetZoom();
        inputBar.ToggleTextWrapAction = () => surfaceView.ToggleTextWrap();
        inputBar.SkipAction = () => surfaceView.SendSkip();
        inputBar.ScrollToBottomAction = () => surfaceView.ScrollToBottom();
        inputBar.NumpadVisibilityChanged = visible =>
            preferences.Edit()!.PutBoolean(NumpadVisiblePreference, visible)!.Apply();

        surfaceView.ViewSettingsChanged += (zoom, wrap) =>
        {
            RunOnUiThread(() => inputBar.UpdateViewSettings(zoom, wrap));
            preferences.Edit()!
                .PutFloat(ZoomScalePreference, zoom)!
                .PutBoolean(TextWrapPreference, wrap)!
                .Apply();
        };
        surfaceView.RightClickModeChanged += active =>
            RunOnUiThread(() => inputBar.UpdateRightClickButtonVisual(active));

        var inputParams = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent);
        rootLayout.AddView(inputBar, inputParams);

        var frame = new FrameLayout(this);
        frame.AddView(rootLayout, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        float density = Resources!.DisplayMetrics!.Density;
        int margin = (int)(12 * density + 0.5f);
        var showControls = new Button(this)
        {
            Text = "▲",
            ContentDescription = "Show controls",
            Alpha = 0.82f,
        };
        showControls.SetAllCaps(false);
        showControls.SetMinWidth((int)(40 * density + 0.5f));
        showControls.SetMinimumWidth((int)(40 * density + 0.5f));
        showControls.SetMinHeight((int)(34 * density + 0.5f));
        showControls.SetMinimumHeight((int)(34 * density + 0.5f));
        showControls.SetPadding((int)(12 * density + 0.5f), 0, (int)(12 * density + 0.5f), 0);
        showControls.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 13f);
        showControls.SetTextColor(Color.White);
        showControls.StateListAnimator = null;

        var handleBg = new GradientDrawable();
        handleBg.SetCornerRadius(18f * density);
        handleBg.SetColor(Color.ParseColor("#D92D1B4E"));
        handleBg.SetStroke(Math.Max(1, (int)(1 * density + 0.5f)), Color.ParseColor("#6C4AB6"));
        showControls.Background = handleBg;

        var showParams = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Bottom | GravityFlags.End);
        showParams.SetMargins(margin, margin, margin, margin);
        frame.AddView(showControls, showParams);

        void SetControlsVisible(bool visible)
        {
            inputBar.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
            showControls.Visibility = visible ? ViewStates.Gone : ViewStates.Visible;
            if (!visible) inputBar.DismissKeyboard();
        }
        void SaveControlsVisibility(bool visible)
        {
            SetControlsVisible(visible);
            preferences.Edit()!.PutBoolean(ControlsVisiblePreference, visible)!.Apply();
        }

        SetControlsVisible(preferences.GetBoolean(ControlsVisiblePreference, true));
        inputBar.HideControlsAction = () => SaveControlsVisibility(false);
        showControls.Click += (_, _) => SaveControlsVisibility(true);
        SetImmersiveContentView(frame);

        // 4. Boot engine on a background thread
        _dispatcher = new MinorShift.Emuera.Platform.EngineDispatcher();
        _dispatcher.UnhandledException += ex =>
        {
            CrashLogger.LogException(ex, "Interpreter callback");
            RunOnUiThread(() => ShowEngineCrashDialog(ex, gameRoot));
        };
        _dispatcher.Post(() =>
        {
            try
            {
                if (IsFinishing || IsDestroyed) return;
                GlobalStatic.Reset();
                GlobalStatic.Paths = new AndroidPlatformPaths(this, gameRoot);
                GlobalStatic.Dialogs = new AndroidPlatformDialogs(this);
                GlobalStatic.Sound = new AndroidPlatformSound();
                GlobalStatic.Lifecycle = new AndroidLifecycle(this);
                ConfigData.Instance.LoadConfig(deferScriptArguments: true);
                LoadCustomFonts();
                if (_closing) return;
                _console = new EmueraConsole(host) { Dispatcher = _dispatcher };
                if (_closing) { _console.Dispose(); return; }
                surfaceView.SetConsole(_console);
                inputBar.SetConsole(_console);
                _console.Initialize();
                if (!_console.IsError)
                    global::Android.Util.Log.Info("EraTW", "Interpreter ready");
            }
            catch (Exception ex)
            {
                CrashLogger.LogException(ex, "Engine thread");
                RunOnUiThread(() => ShowEngineCrashDialog(ex, gameRoot));
            }
        });
    }

    private void ShowEngineCrashDialog(Exception ex, string gameRoot)
    {
        if (IsFinishing || IsDestroyed) return;
        string logHint = !string.IsNullOrEmpty(gameRoot)
            ? $"\n\nA crash log has been saved to:\n{gameRoot}/emuera_crash.log"
            : "\n\nA crash log has been saved to app storage.";
        new AlertDialog.Builder(this)!
            .SetTitle("Engine Error")!
            .SetMessage($"The game engine encountered an error:\n\n{ex.GetType().Name}: {ex.Message}{logHint}")!
            .SetPositiveButton("OK", (_, _) => Finish())!
            .SetCancelable(false)!
            .Show();
    }

    protected override void OnDestroy()
    {
        _closing = true;
        _console?.Quit();
        _dispatcher?.Dispose();
        var closingConsole = _console;
        if (_dispatcher != null)
            _ = _dispatcher.Completion.ContinueWith(_ =>
            {
                lock (MinorShift.Emuera.Platform.EngineDispatcher.SessionSyncRoot)
                    if (ReferenceEquals(GlobalStatic.Console, closingConsole)) GlobalStatic.Reset();
            });
        base.OnDestroy();
    }

    private static void LoadCustomFonts()
    {
        var fontDir = MinorShift.Emuera.Program.FontDir;
        if (!Directory.Exists(fontDir)) return;

        foreach (var file in Directory.GetFiles(fontDir, "*.*", SearchOption.TopDirectoryOnly))
        {
            var ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
            if (ext != ".ttf" && ext != ".otf" && ext != ".ttc") continue;
            try
            {
                var tf = SKTypeface.FromFile(file);
                if (tf != null)
                {
                    GlobalStatic.CustomFontPaths.Add(file);
                    GlobalStatic.CustomFontFamilyNames.Add(tf.FamilyName);
                    tf.Dispose();
                }
            }
            catch { }
        }
    }
}
