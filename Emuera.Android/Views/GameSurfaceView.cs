using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using SkiaSharp;
using MinorShift.Emuera;
using MinorShift.Emuera.GameView;
using MinorShift.Emuera.Platform;
using System.Drawing;
using System.Runtime.InteropServices;

namespace Emuera.Android.Views;

/// <summary>
/// Custom Android View that renders the ERA console display lines using SkiaSharp.
/// Touch events are translated to button clicks and scroll gestures.
/// Renders Skia content directly into the Android bitmap.
/// Supports kinetic (fling) scrolling and right-click mode simulation.
/// </summary>
public class GameSurfaceView : View
{
    private EmueraConsole? _console;

    // Scroll state
    private float _scrollOffsetY = 0f;
    private float _totalContentHeight = 0f;
    private float _lastTouchY = 0f;
    private bool _isScrolling = false;

    // Kinetic (fling) scrolling
    private readonly OverScroller _overScroller;
    private VelocityTracker? _velocityTracker;
    private readonly Handler _flingHandler;
    private readonly Java.Lang.Runnable _flingRunnable;
    private float _flingScrollBase = 0f;   // _scrollOffsetY when fling started

    // Pinch zoom is applied to the rendered console while touch coordinates remain in view pixels.
    private float _zoom = 1f;
    private readonly ScaleGestureDetector _scaleDetector;
    private bool _pinchGestureActive;
    private const float MinZoom = 0.6f;
    private const float MaxZoom = 2.5f;

    // Scroll throttle: limit PostInvalidate rate during continuous scroll to ~60 fps
    private long _lastScrollInvalidateMs = 0L;
    private const long ScrollInvalidateIntervalMs = 16L;

    // Button hit regions (rebuilt each paint pass)
    private readonly List<(SKRect bounds, ConsoleButtonString button)> _buttonRects = [];

    // Font / paint cache
    private readonly Dictionary<(string? family, float size, bool bold, bool italic), SKTypeface> _typefaceCache = [];
    private readonly SKPaint _textPaint = new() { IsAntialias = true };

    // CJK fallback typeface — lazily resolved on first text draw
    private SKTypeface? _cjkFallback;
    private bool _cjkFallbackResolved;

    // Gesture detector for long-press copy
    private readonly GestureDetector _gestureDetector;

    [DllImport("libjnigraphics.so")]
    private static extern int AndroidBitmap_lockPixels(IntPtr env, IntPtr bitmap, out IntPtr pixels);

    [DllImport("libjnigraphics.so")]
    private static extern int AndroidBitmap_unlockPixels(IntPtr env, IntPtr bitmap);

    private global::Android.Graphics.Bitmap? _androidBitmap;
    private volatile bool _skBitmapDirty = true;
    private bool _renderReported;

    // Right-click mode: when true, the next tap fires a right-click instead of left-click.
    private bool _rightClickMode = false;

    // Mouse button constants matching System.Windows.Forms.MouseButtons values expected by the engine.
    private const int MouseButtonLeft  = 0x100000; // MouseButtons.Left
    private const int MouseButtonRight = 0x200000; // MouseButtons.Right

    public GameSurfaceView(Context context) : base(context)
    {
        _gestureDetector = new GestureDetector(context, new LongPressListener(this));
        _scaleDetector = new ScaleGestureDetector(context, new PinchZoomListener(this));
        LongClickable = true;

        _overScroller = new OverScroller(context);
        _flingHandler = new Handler(Looper.MainLooper!);
        _flingRunnable = new Java.Lang.Runnable(TickFling);
    }

    /// <summary>
    /// Returns <c>true</c> when right-click mode is active.
    /// The next tap will fire a right-click; mode resets automatically after the tap.
    /// </summary>
    public bool RightClickMode => _rightClickMode;

    /// <summary>Toggles right-click mode and returns the new state.</summary>
    public bool ToggleRightClickMode()
    {
        _rightClickMode = !_rightClickMode;
        return _rightClickMode;
    }

    /// <summary>
    /// Marks the SkiaSharp bitmap as needing a full redraw and schedules a view invalidation.
    /// Call this whenever the engine content has changed (new text lines, selection change, etc.).
    /// </summary>
    public void MarkDirty()
    {
        _skBitmapDirty = true;
        PostInvalidate();
    }

    /// <summary>Called after construction to break the circular dependency with EmueraConsole.</summary>
    internal void SetConsole(EmueraConsole console)
    {
        _console = console;
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        _androidBitmap?.Dispose();
        _androidBitmap = w > 0 && h > 0
            ? global::Android.Graphics.Bitmap.CreateBitmap(w, h, global::Android.Graphics.Bitmap.Config.Argb8888!)
            : null;
        _skBitmapDirty = true;
    }

    protected override void OnDraw(global::Android.Graphics.Canvas? canvas)
    {
        base.OnDraw(canvas!);
        if (canvas == null || _androidBitmap == null) return;

        if (_skBitmapDirty)
        {
            object? sync = _console?.Dispatcher?.SyncRoot;
            bool entered = sync == null || Monitor.TryEnter(sync);
            if (entered)
            {
                try
                {
                    DrawIntoBitmap(_androidBitmap);
                }
                finally { if (sync != null) Monitor.Exit(sync); }
            }
            else PostInvalidateDelayed(16);

        }
        canvas.DrawBitmap(_androidBitmap, 0, 0, null);
    }

    private void DrawIntoBitmap(global::Android.Graphics.Bitmap bitmap)
    {
        var env = global::Android.Runtime.JNIEnv.Handle;
        if (AndroidBitmap_lockPixels(env, bitmap.Handle, out var pixels) != 0)
            return;
        try
        {
            var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, pixels, bitmap.RowBytes);
            if (surface == null) return;
            _skBitmapDirty = false;
            surface.Canvas.Clear(SKColors.Black);
            DrawConsole(surface.Canvas, bitmap.Width, bitmap.Height);
            surface.Canvas.Flush();
            if (!_renderReported && _console?.DisplayLineList.Count > 0)
            {
                _renderReported = true;
                global::Android.Util.Log.Info("EraTW", "Game surface rendered");
            }
        }
        finally { AndroidBitmap_unlockPixels(env, bitmap.Handle); }
    }

    private void DrawConsole(SKCanvas canvas, int viewWidth, int viewHeight)
    {
        _buttonRects.Clear();

        if (_console == null) return;

        var background = _console.bgColor;
        canvas.Clear(new SKColor(background.R, background.G, background.B, background.A));

        var lines = _console.DisplayLineList;
        if (lines == null || lines.Count == 0)
            return;

        // Scale around the top-left corner, keeping hit-testing and scroll offsets in view pixels.
        canvas.Save();
        canvas.Scale(_zoom);
        viewWidth = (int)Math.Ceiling(viewWidth / _zoom);
        viewHeight = (int)Math.Ceiling(viewHeight / _zoom);

        // Clip all rendering to the view bounds so content never spills outside.
        canvas.ClipRect(new SKRect(0, 0, viewWidth, viewHeight));

        int lineHeight = MinorShift.Emuera.Config.LineHeight;
        IConsoleHost? host = _console.Window;
        int scrollPos = host?.ScrollPosition ?? lines.Count;
        _totalContentHeight = lines.Count * lineHeight * _zoom;

        // Apply user-initiated scroll: offsets are in screen pixels, rendering is in logical pixels.
        int userScrollLines = (int)(_scrollOffsetY / (_zoom * lineHeight));
        int bottomLine = Math.Min(scrollPos, lines.Count) - 1 - userScrollLines;
        bottomLine = Math.Max(0, bottomLine);

        // Walk lines upward from the bottom-most visible line
        float y = viewHeight - lineHeight;
        for (int i = bottomLine; i >= 0 && y > -lineHeight; i--)
        {
            ConsoleDisplayLine line = lines[i];
            DrawDisplayLine(canvas, line, 0, y, viewWidth);
            y -= lineHeight;
        }
        float islandY = 0;
        foreach (var line in _console.HtmlIslandLines)
        {
            DrawDisplayLine(canvas, line, 0, islandY, viewWidth);
            islandY += lineHeight;
        }
        canvas.Restore();
    }

    private void DrawDisplayLine(SKCanvas canvas, ConsoleDisplayLine line, float startX, float lineY, int viewWidth)
    {
        float x = startX;

        foreach (var button in line.Buttons)
        {
            float bx = button.PointX >= 0 ? button.PointX : x;

            foreach (var part in button.StrArray)
            {
                if (part is ConsoleStyledString css)
                {
                    DrawStyledString(canvas, css, bx, lineY, button);
                    if (button.IsButton && css.Width > 0)
                    {
                        var bounds = new SKRect(bx, lineY, bx + css.Width, lineY + MinorShift.Emuera.Config.LineHeight);
                        _buttonRects.Add((bounds, button));
                    }
                    bx += css.Width;
                }
                else
                {
                    if (part is ConsoleImagePart image)
                    {
                        image.Draw(canvas, (int)bx, (int)lineY, _console!.ButtonIsSelected(button));
                        if (button.IsButton && image.Width > 0)
                            _buttonRects.Add((new SKRect(bx, lineY + image.Top, bx + image.Width, lineY + image.Bottom), button));
                    }
                    else if (part is ConsoleRectangleShapePart rectangle)
                        rectangle.Draw(canvas, bx, lineY, _console!.ButtonIsSelected(button));
                    bx += part.Width;
                }
            }

            x = bx;
        }
    }

    private void DrawStyledString(SKCanvas canvas, ConsoleStyledString css, float x, float y, ConsoleButtonString button)
    {
        if (string.IsNullOrEmpty(css.Str) || css.Error)
            return;

        EngineFont font = css.Font;
        var typeface = GetTypeface(font);

        // Choose color: use button color if this button is currently selected
        System.Drawing.Color sysColor = (_console!.ButtonIsSelected(button) && button.IsButton)
            ? css.DisplayButtonColor
            : css.DisplayColor;

        _textPaint.Typeface = typeface;
        _textPaint.TextSize = font.SizeInPixels;
        _textPaint.Color = new SKColor(sysColor.R, sysColor.G, sysColor.B, sysColor.A);
        _textPaint.FakeBoldText = font.IsBold && typeface != null && !typeface.IsBold;

        // SkiaSharp draws text with baseline at y; add font size to move to correct position
        float baseline = y + font.SizeInPixels;

        // Draw with per-character CJK fallback so Japanese glyphs render even when
        // the primary typeface (e.g. a Windows font name not found on Android) lacks them.
        DrawTextWithCjkFallback(canvas, css.Str, x, baseline, _textPaint);

        if (font.IsUnderline)
            canvas.DrawLine(x, baseline + 2, x + css.Width, baseline + 2, _textPaint);
        if (font.IsStrikeout)
            canvas.DrawLine(x, y + font.SizeInPixels / 2f, x + css.Width, y + font.SizeInPixels / 2f, _textPaint);
    }

    /// <summary>
    /// Draws <paramref name="text"/> using <paramref name="paint"/>'s current typeface for
    /// characters that are present in that face, and the CJK fallback typeface for any
    /// characters (e.g. Japanese kana/kanji) that the primary face does not have.
    /// Uses <see cref="System.Text.Rune"/> iteration to correctly handle surrogate pairs.
    /// </summary>
    private void DrawTextWithCjkFallback(SKCanvas canvas, string text, float x, float baseline, SKPaint paint)
    {
        var primary = paint.Typeface;
        var fallback = GetCjkFallback();

        // Fast path: primary font has all glyphs, or no fallback available.
        if (fallback == null || primary == null || primary.ContainsGlyphs(text))
        {
            canvas.DrawText(text, x, baseline, paint);
            return;
        }

        // Slow path: walk Unicode scalar values (Runes) so surrogate pairs are handled
        // correctly. Split into contiguous runs that all use the same font.
        float cx = x;
        int runStart = 0;       // char index in `text` where the current run began
        bool usingFallback = false;
        bool runStarted = false;

        void FlushRun(int endCharIdx)
        {
            if (!runStarted || endCharIdx <= runStart) return;
            string run = text.Substring(runStart, endCharIdx - runStart);
            paint.Typeface = usingFallback ? fallback : primary;
            canvas.DrawText(run, cx, baseline, paint);
            cx += paint.MeasureText(run);
            runStart = endCharIdx;
        }

        int charIdx = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bool needsFallback = primary.GetGlyph(rune.Value) == 0;

            if (!runStarted)
            {
                usingFallback = needsFallback;
                runStarted = true;
            }
            else if (needsFallback != usingFallback)
            {
                FlushRun(charIdx);
                usingFallback = needsFallback;
            }

            charIdx += rune.Utf16SequenceLength;
        }
        FlushRun(charIdx); // flush the final run

        // Restore the paint typeface to primary so callers are unaffected.
        paint.Typeface = primary;
    }

    private SKTypeface GetTypeface(EngineFont font)
    {
        var key = (font.FamilyName, font.SizeInPixels, font.IsBold, font.IsItalic);
        if (_typefaceCache.TryGetValue(key, out var cached))
            return cached;

        var weight = font.IsBold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal;
        var slant  = font.IsItalic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright;

        SKTypeface? typeface = null;

        // 1. Check fonts the game placed in its font/ directory (e.g. NotoSansJP-Regular.ttf).
        if (!string.IsNullOrEmpty(font.FamilyName))
        {
            for (int i = 0; i < GlobalStatic.CustomFontFamilyNames.Count; i++)
            {
                if (GlobalStatic.CustomFontFamilyNames[i].Equals(
                        font.FamilyName, StringComparison.OrdinalIgnoreCase))
                {
                    typeface = SKTypeface.FromFile(GlobalStatic.CustomFontPaths[i]);
                    break;
                }
            }
        }

        // 2. Try system-installed fonts (works for "sans-serif", "serif", etc.).
        if (typeface == null && !string.IsNullOrEmpty(font.FamilyName))
            typeface = SKTypeface.FromFamilyName(font.FamilyName, weight, SKFontStyleWidth.Normal, slant);

        // 3. Fall back: use the best CJK-capable font we can find (user-supplied or system).
        typeface ??= GetCjkFallback();

        // 4. Absolute last resort — should never be reached.
        typeface ??= SKTypeface.FromFamilyName("sans-serif", weight, SKFontStyleWidth.Normal, slant)
                  ?? SKTypeface.Default;

        _typefaceCache[key] = typeface;
        return typeface;
    }

    /// <summary>
    /// Returns the best CJK-capable typeface available on this device, checking:
    /// <list type="number">
    ///   <item>Fonts supplied by the user in the game's <c>font/</c> directory.</item>
    ///   <item>Well-known Android system font paths (Noto Sans CJK, DroidSansFallback).</item>
    /// </list>
    /// The result is cached after the first call.
    /// </summary>
    private SKTypeface? GetCjkFallback()
    {
        if (_cjkFallbackResolved) return _cjkFallback;
        _cjkFallbackResolved = true;

        // Probe string covers hiragana, katakana and a common kanji.
        const string cjkProbe = "あアー字";

        // 1. User-supplied fonts from the game's font/ directory.
        for (int i = 0; i < GlobalStatic.CustomFontPaths.Count; i++)
        {
            try
            {
                var tf = SKTypeface.FromFile(GlobalStatic.CustomFontPaths[i]);
                if (tf != null && tf.ContainsGlyphs(cjkProbe))
                {
                    _cjkFallback = tf;
                    return _cjkFallback;
                }
                tf?.Dispose();
            }
            catch { }
        }

        // 2. Well-known Android system CJK font paths (vary by OEM and Android version).
        string[] systemCjkPaths =
        [
            "/system/fonts/NotoSansCJK-Regular.ttc",
            "/system/fonts/NotoSansCJKjp-Regular.otf",
            "/system/fonts/NotoSansJP-Regular.otf",
            "/system/fonts/DroidSansFallback.ttf",
            "/system/fonts/DroidSansFallbackFull.ttf",
        ];
        foreach (var path in systemCjkPaths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var tf = SKTypeface.FromFile(path);
                if (tf != null)
                {
                    _cjkFallback = tf;
                    return _cjkFallback;
                }
            }
            catch { }
        }

        return null;
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return base.OnTouchEvent(e);

        // Pinch takes priority over taps and scrolling.
        _scaleDetector.OnTouchEvent(e);
        if (_scaleDetector.IsInProgress || e.Action == MotionEventActions.PointerDown)
            _pinchGestureActive = true;
        if (_pinchGestureActive)
        {
            _isScrolling = false;
            _overScroller.ForceFinished(true);
            _flingHandler.RemoveCallbacks(_flingRunnable);
            if (e.Action == MotionEventActions.Up || e.Action == MotionEventActions.Cancel)
            {
                _pinchGestureActive = false;
                _velocityTracker?.Recycle();
                _velocityTracker = null;
            }
            return true;
        }

        // Let the gesture detector handle long-press (copy to clipboard).
        _gestureDetector.OnTouchEvent(e);

        // Track velocity for kinetic fling on ACTION_UP.
        if (_velocityTracker == null)
            _velocityTracker = VelocityTracker.Obtain();
        if (_velocityTracker == null) return base.OnTouchEvent(e);
        _velocityTracker.AddMovement(e);

        float x = e.GetX();
        float y = e.GetY();

        switch (e.Action)
        {
            case MotionEventActions.Down:
                // Stop any in-progress fling so the user can grab the content.
                _overScroller.ForceFinished(true);
                _flingHandler.RemoveCallbacks(_flingRunnable);
                _velocityTracker.Clear();
                _velocityTracker.AddMovement(e);
                _lastTouchY = y;
                _isScrolling = false;
                return true;

            case MotionEventActions.Move:
                float dy = y - _lastTouchY;
                if (_isScrolling || Math.Abs(dy) > 8)
                {
                    _isScrolling = true;
                    _scrollOffsetY = Math.Clamp(_scrollOffsetY - dy,
                        0f, Math.Max(0f, _totalContentHeight - Height));
                    _lastTouchY = y;

                    // Throttle PostInvalidate to avoid flooding the render queue.
                    long now = System.Environment.TickCount64;
                    if (now - _lastScrollInvalidateMs >= ScrollInvalidateIntervalMs)
                    {
                        _lastScrollInvalidateMs = now;
                        _skBitmapDirty = true;
                        PostInvalidate();
                    }
                }
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                if (!_isScrolling && e.Action == MotionEventActions.Up)
                {
                    HandleTap(x, y);
                }
                else if (_isScrolling)
                {
                    // Compute fling velocity and start kinetic scroll.
                    _velocityTracker?.ComputeCurrentVelocity(1000);
                    float vy = _velocityTracker?.GetYVelocity(0) ?? 0f;
                    if (Math.Abs(vy) > 50)
                    {
                        float maxScroll = Math.Max(0f, _totalContentHeight - Height);
                        _flingScrollBase = _scrollOffsetY;
                        _overScroller.ForceFinished(true);
                        // Fling: note OverScroller uses positive Y = downward; our scroll
                        // offset increases as the user scrolls up, so negate vy.
                        _overScroller.Fling(
                            startX: 0, startY: (int)_scrollOffsetY,
                            velocityX: 0, velocityY: -(int)vy,
                            minX: 0, maxX: 0,
                            minY: 0, maxY: (int)maxScroll);
                        _flingHandler.Post(_flingRunnable);
                    }
                }
                _velocityTracker?.Recycle();
                _velocityTracker = null;
                return true;
        }

        return base.OnTouchEvent(e);
    }

    /// <summary>
    /// Called each frame during a fling animation to advance the scroll position.
    /// Reschedules itself until the fling decelerates to a stop.
    /// </summary>
    private void TickFling()
    {
        if (!_overScroller.ComputeScrollOffset()) return;

        float newScroll = Math.Clamp(
            _overScroller.CurrY,
            0f, Math.Max(0f, _totalContentHeight - Height));

        if (Math.Abs(newScroll - _scrollOffsetY) > 0.5f)
        {
            _scrollOffsetY = newScroll;
            _skBitmapDirty = true;
            PostInvalidate();
        }

        if (!_overScroller.IsFinished)
            _flingHandler.Post(_flingRunnable);
    }

    /// <summary>
    /// Collects the text currently visible on screen and copies it to the clipboard.
    /// Invoked on long-press via <see cref="LongPressListener"/>.
    /// </summary>
    internal void CopyVisibleTextToClipboard()
    {
        if (_console == null) return;

        var lines = _console.DisplayLineList;
        if (lines == null || lines.Count == 0) return;

        int lineHeight = MinorShift.Emuera.Config.LineHeight;
        IConsoleHost? host = _console.Window;
        int scrollPos = host?.ScrollPosition ?? lines.Count;
        int userScrollLines = (int)(_scrollOffsetY / lineHeight);
        int bottomLine = Math.Min(scrollPos, lines.Count) - 1 - userScrollLines;
        bottomLine = Math.Max(0, bottomLine);

        int visibleLines = Height / lineHeight + 1;
        int topLine = Math.Max(0, bottomLine - visibleLines + 1);

        var sb = new System.Text.StringBuilder();
        for (int i = topLine; i <= bottomLine; i++)
        {
            foreach (var button in lines[i].Buttons)
                foreach (var part in button.StrArray)
                    if (part is ConsoleStyledString css)
                        sb.Append(css.Str);
            sb.AppendLine();
        }

        var clipboard = (ClipboardManager?)Context?.GetSystemService(global::Android.Content.Context.ClipboardService);
        if (clipboard != null)
        {
            clipboard.PrimaryClip = ClipData.NewPlainText("Emuera", sb.ToString());
            // Brief toast confirmation
            global::Android.Widget.Toast.MakeText(Context, "Text copied", global::Android.Widget.ToastLength.Short)?.Show();
        }
    }

    /// <summary>GestureDetector listener that triggers text-copy on long-press.</summary>
    private sealed class LongPressListener(GameSurfaceView owner) : Java.Lang.Object, GestureDetector.IOnGestureListener
    {
        public bool OnDown(MotionEvent? e) => false;
        public bool OnFling(MotionEvent? e1, MotionEvent? e2, float vX, float vY) => false;
        public void OnLongPress(MotionEvent? e) => owner.CopyVisibleTextToClipboard();
        public bool OnScroll(MotionEvent? e1, MotionEvent? e2, float dX, float dY) => false;
        public void OnShowPress(MotionEvent? e) { }
        public bool OnSingleTapUp(MotionEvent? e) => false;
    }

    private sealed class PinchZoomListener(GameSurfaceView owner) : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        public override bool OnScale(ScaleGestureDetector detector)
        {
            float previousZoom = owner._zoom;
            owner._zoom = Math.Clamp(previousZoom * detector.ScaleFactor, MinZoom, MaxZoom);
            if (Math.Abs(owner._zoom - previousZoom) > 0.001f)
            {
                owner._scrollOffsetY = Math.Clamp(owner._scrollOffsetY, 0f,
                    Math.Max(0f, owner._totalContentHeight - owner.Height));
                owner._skBitmapDirty = true;
                owner.PostInvalidate();
            }
            return true;
        }
    }

    private void HandleTap(float x, float y)
    {
        if (_console == null) return;
        x /= _zoom;
        y /= _zoom;

        bool isRightClick = _rightClickMode;
        // Auto-reset right-click mode so each tap requires an explicit re-toggle.
        _rightClickMode = false;

        if (isRightClick)
        {
            // Send a right-click mouse event. The engine handles this for INPUTMOUSEKEY
            // (WAITPRIM) states. Games that support MOUSEB/right-click will respond.
            _console.Dispatch(() => _console.MouseDown(new System.Drawing.Point((int)x, (int)y), MouseButtonRight));
            return;
        }

        // Left-click: check text button hit regions first.
        foreach (var (bounds, button) in _buttonRects)
        {
            if (bounds.Contains(x, y))
            {
                _console.Dispatch(() => _console.PressEnterKey(false, button.IsInteger ? button.Input.ToString() : button.Inputs, true));
                return;
            }
        }

        // No text button hit: send a raw left-click for INPUTMOUSEKEY (WAITPRIM) scenarios.
        _console.Dispatch(() =>
        {
            if (_console.IsWaitingEnterKey) _console.PressEnterKey(false, "", true);
            else _console.MouseDown(new System.Drawing.Point((int)x, (int)y), MouseButtonLeft);
        });
    }

    /// <summary>Called by AndroidConsoleHost.ScrollToBottom to reset scroll offset.</summary>
    public void ScrollToBottom()
    {
        _overScroller.ForceFinished(true);
        _flingHandler.RemoveCallbacks(_flingRunnable);
        _scrollOffsetY = 0f;
        _skBitmapDirty = true;
        PostInvalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _flingHandler.RemoveCallbacks(_flingRunnable);
            _velocityTracker?.Recycle();
            _velocityTracker = null;
            _overScroller.Dispose();
            _textPaint.Dispose();
            _androidBitmap?.Dispose();
            _cjkFallback?.Dispose();
            foreach (var tf in _typefaceCache.Values)
                tf?.Dispose();
            _typefaceCache.Clear();
        }
        base.Dispose(disposing);
    }
}

