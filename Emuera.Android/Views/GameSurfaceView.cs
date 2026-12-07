using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using SkiaSharp;
using MinorShift.Emuera;
using MinorShift.Emuera.GameProc;
using MinorShift.Emuera.GameView;
using MinorShift.Emuera.Platform;
using System.Runtime.InteropServices;

namespace Emuera.Android.Views;

/// <summary>
/// Custom Android View that renders the ERA console display lines using SkiaSharp.
/// Supports pinch-to-zoom and button zoom with dynamic text wrapping, kinetic 2D scrolling,
/// tactile screen tapping with press highlights and ripple feedback, tooltips, and clipboard copy.
/// </summary>
public class GameSurfaceView : View
{
    private EmueraConsole? _console;

    // Scroll state (screen pixels)
    private float _scrollOffsetY = 0f;
    private float _scrollOffsetX = 0f;
    private float _maxScrollY = 0f;
    private float _maxScrollX = 0f;
    private float _lastTouchX = 0f;
    private float _lastTouchY = 0f;
    private float _downX = 0f;
    private float _downY = 0f;
    private int _activePointerId = MotionEvent.InvalidPointerId;
    private bool _isScrolling = false;
    private bool _longPressTriggered = false;

    // Kinetic (fling) scrolling & overlay animations
    private readonly OverScroller _overScroller;
    private VelocityTracker? _velocityTracker;
    private readonly Handler _animHandler;
    private readonly Java.Lang.Runnable _animRunnable;

    // Zoom & text wrapping state
    private const float MinZoom = 0.4f;
    private const float MaxZoom = 3.5f;
    private const float DefaultZoom = 1.0f;
    private const float ZoomStep = 0.15f;
    private const float HorizontalPaddingLogical = 8f;

    private float _zoom = DefaultZoom;
    private bool _textWrapEnabled = true;
    private readonly ScaleGestureDetector _scaleDetector;
    private bool _pinchGestureActive;

    // Wrap cache keyed by ConsoleDisplayLine reference
    private readonly Dictionary<ConsoleDisplayLine, IReadOnlyList<WrappedVisualRow>> _wrapCache =
        new(ReferenceEqualityComparer.Instance);
    private int _cachedWrapWidthPx = -1;
    private bool _cachedWrapEnabled = true;

    // Scroll throttle: limit PostInvalidate rate during continuous scroll to ~60 fps
    private long _lastScrollInvalidateMs = 0L;
    private const long ScrollInvalidateIntervalMs = 16L;

    // Hit-test entries in untranslated logical coordinates (screen / _zoom)
    private readonly List<HitTarget> _buttonRects = [];
    private readonly List<string> _visibleRowTexts = [];
    private ConsoleButtonString? _pressedButton;

    // Font / paint cache
    private readonly Dictionary<(string? family, float size, bool bold, bool italic), SKTypeface> _typefaceCache = [];
    private readonly SKPaint _textPaint = new() { IsAntialias = true };
    private readonly SKPaint _measurePaint = new() { IsAntialias = true };
    private readonly SKPaint _pressBgPaint = new() { IsAntialias = true, Color = new SKColor(155, 114, 216, 70) };

    // CJK fallback typeface — lazily resolved on first text draw
    private SKTypeface? _cjkFallback;
    private bool _cjkFallbackResolved;

    // Gesture detector for long-press tooltip / copy
    private readonly GestureDetector _gestureDetector;

    // Tap ripple & zoom/wrap HUD overlay (drawn in screen pixels on Android Canvas)
    private float _rippleX;
    private float _rippleY;
    private long _rippleStartMs;
    private const long RippleDurationMs = 240L;

    private string? _hudText;
    private long _hudHideAtMs;
    private const long HudDisplayMs = 1200L;
    private const long HudFadeMs = 300L;

    private readonly global::Android.Graphics.Paint _overlayPaint = new(PaintFlags.AntiAlias);
    private readonly global::Android.Graphics.Paint _overlayTextPaint = new(PaintFlags.AntiAlias);
    private readonly global::Android.Graphics.RectF _hudRect = new();

    [DllImport("libjnigraphics.so")]
    private static extern int AndroidBitmap_lockPixels(IntPtr env, IntPtr bitmap, out IntPtr pixels);

    [DllImport("libjnigraphics.so")]
    private static extern int AndroidBitmap_unlockPixels(IntPtr env, IntPtr bitmap);

    private global::Android.Graphics.Bitmap? _androidBitmap;
    private volatile bool _skBitmapDirty = true;
    private bool _renderReported;

    // Right-click mode: when true, the next tap fires a right-click / skip instead of left-click.
    private bool _rightClickMode = false;

    // Mouse button constants matching System.Windows.Forms.MouseButtons values expected by the engine.
    private const int MouseButtonLeft = 0x100000;
    private const int MouseButtonRight = 0x200000;

    private readonly struct HitTarget(SKRect bounds, ConsoleButtonString button, bool isSelectable)
    {
        public SKRect Bounds { get; } = bounds;
        public ConsoleButtonString Button { get; } = button;
        public bool IsSelectable { get; } = isSelectable;
    }

    public GameSurfaceView(Context context) : base(context)
    {
        _gestureDetector = new GestureDetector(context, new LongPressListener(this));
        _scaleDetector = new ScaleGestureDetector(context, new PinchZoomListener(this));
        LongClickable = true;
        HapticFeedbackEnabled = true;

        _overScroller = new OverScroller(context);
        _animHandler = new Handler(Looper.MainLooper!);
        _animRunnable = new Java.Lang.Runnable(TickAnimations);

        float density = context.Resources?.DisplayMetrics?.Density ?? 2f;
        _overlayTextPaint.Color = global::Android.Graphics.Color.White;
        _overlayTextPaint.TextSize = 13f * density;
        _overlayTextPaint.TextAlign = global::Android.Graphics.Paint.Align.Center;
        _overlayTextPaint.SetTypeface(Typeface.DefaultBold);
    }

    /// <summary>Current zoom scale factor.</summary>
    public float Zoom => _zoom;

    /// <summary>Whether dynamic text wrapping to the viewport width is enabled.</summary>
    public bool TextWrapEnabled => _textWrapEnabled;

    /// <summary>
    /// Returns <c>true</c> when right-click mode is active.
    /// The next tap will fire a right-click; mode resets automatically after the tap.
    /// </summary>
    public bool RightClickMode => _rightClickMode;

    /// <summary>Fired whenever zoom scale or text wrap mode changes.</summary>
    public event Action<float, bool>? ViewSettingsChanged;

    /// <summary>Fired whenever right-click mode changes (including auto-reset after a tap).</summary>
    public event Action<bool>? RightClickModeChanged;

    /// <summary>Applies persisted zoom and text-wrap settings during activity creation.</summary>
    public void ConfigureInitialViewSettings(float zoom, bool textWrapEnabled)
    {
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        _textWrapEnabled = textWrapEnabled;
        _wrapCache.Clear();
        _cachedWrapWidthPx = -1;
        _skBitmapDirty = true;
    }

    /// <summary>Updates zoom scale, preserves vertical reading position, and reflows text.</summary>
    public void SetZoom(float zoom, bool showHud = true)
    {
        float clamped = Math.Clamp(zoom, MinZoom, MaxZoom);
        float previous = _zoom;
        if (Math.Abs(clamped - previous) < 0.001f)
        {
            if (showHud) ShowHud($"{Math.Round(_zoom * 100)}%");
            return;
        }

        _zoom = clamped;
        _scrollOffsetY = Math.Max(0f, _scrollOffsetY * (_zoom / previous));
        if (_textWrapEnabled)
            _scrollOffsetX = 0f;

        _wrapCache.Clear();
        _cachedWrapWidthPx = -1;
        _skBitmapDirty = true;

        if (showHud)
            ShowHud($"{Math.Round(_zoom * 100)}% · {(_textWrapEnabled ? "Wrap ON" : "Wrap OFF")}");

        ViewSettingsChanged?.Invoke(_zoom, _textWrapEnabled);
        PostInvalidate();
    }

    /// <summary>Increases zoom by one step.</summary>
    public void ZoomIn() => SetZoom(MathF.Round((_zoom + ZoomStep) * 100f) / 100f);

    /// <summary>Decreases zoom by one step.</summary>
    public void ZoomOut() => SetZoom(MathF.Round((_zoom - ZoomStep) * 100f) / 100f);

    /// <summary>Resets zoom back to 100%.</summary>
    public void ResetZoom() => SetZoom(DefaultZoom);

    /// <summary>Toggles dynamic text wrapping on or off and returns the new state.</summary>
    public bool ToggleTextWrap()
    {
        _textWrapEnabled = !_textWrapEnabled;
        if (_textWrapEnabled)
            _scrollOffsetX = 0f;

        _wrapCache.Clear();
        _cachedWrapWidthPx = -1;
        _skBitmapDirty = true;

        ShowHud(_textWrapEnabled ? "Wrap ON" : "Wrap OFF");
        ViewSettingsChanged?.Invoke(_zoom, _textWrapEnabled);
        PostInvalidate();
        return _textWrapEnabled;
    }

    /// <summary>Toggles right-click mode and returns the new state.</summary>
    public bool ToggleRightClickMode()
    {
        _rightClickMode = !_rightClickMode;
        RightClickModeChanged?.Invoke(_rightClickMode);
        return _rightClickMode;
    }

    /// <summary>Sends a fast-forward / message-skip action to the engine.</summary>
    public void SendSkip()
    {
        _console?.Dispatch(() => _console.PressEnterKey(true, "", true));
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
        _wrapCache.Clear();
        _cachedWrapWidthPx = -1;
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
            else
            {
                PostInvalidateDelayed(16);
            }
        }

        canvas.DrawBitmap(_androidBitmap, 0, 0, null);
        DrawScreenOverlays(canvas);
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
        _visibleRowTexts.Clear();

        if (_console == null) return;

        var background = _console.bgColor;
        canvas.Clear(new SKColor(background.R, background.G, background.B, background.A));

        var lines = _console.DisplayLineList;
        if (lines == null) return;

        float logicalWidth = viewWidth / _zoom;
        float logicalHeight = viewHeight / _zoom;
        float padX = HorizontalPaddingLogical;
        float wrapWidth = Math.Max(48f, logicalWidth - padX * 2f);
        int wrapWidthKey = (int)Math.Floor(wrapWidth);

        if (wrapWidthKey != _cachedWrapWidthPx || _textWrapEnabled != _cachedWrapEnabled)
        {
            _wrapCache.Clear();
            _cachedWrapWidthPx = wrapWidthKey;
            _cachedWrapEnabled = _textWrapEnabled;
        }
        else if (_wrapCache.Count > Math.Max(lines.Count * 2, 1024))
        {
            _wrapCache.Clear();
        }

        IReadOnlyList<WrappedVisualRow> GetWrappedRows(ConsoleDisplayLine line)
        {
            if (_wrapCache.TryGetValue(line, out var cached))
                return cached;
            var computed = ConsoleWrapLayout.WrapLine(line, wrapWidth, _textWrapEnabled, MeasureStyledText);
            _wrapCache[line] = computed;
            return computed;
        }

        int lineHeight = Math.Max(1, MinorShift.Emuera.Config.LineHeight);
        IConsoleHost? host = _console.Window;
        int rawScrollPos = host?.ScrollPosition ?? lines.Count;
        int effectiveScrollPos = lines.Count == 0
            ? 0
            : Math.Clamp(rawScrollPos > 0 ? rawScrollPos : lines.Count, 0, lines.Count);

        bool canSelectButtons = _console.IsError ||
            (!_console.IsWaitingEnterKey && _console.inputReq != null && _console.inputReq.NeedValue);
        bool intOnlyInput = _console.inputReq != null &&
            (_console.inputReq.InputType == InputType.IntValue || _console.inputReq.InputType == InputType.IntButton);
        long activeGen = _console.LastButtonGeneration;

        var visibleRows = new List<(float rowY, WrappedVisualRow row)>();
        float maxRowWidth = 0f;
        int wrappedLinesCount = 0;
        int wrappedRowsCount = 0;

        void CollectVisibleRows(float scrollOffsetPx, out float topEdgeY, out bool reachedTop)
        {
            visibleRows.Clear();
            maxRowWidth = 0f;
            wrappedLinesCount = 0;
            wrappedRowsCount = 0;

            float y = logicalHeight - lineHeight + (scrollOffsetPx / _zoom);
            reachedTop = effectiveScrollPos == 0;

            for (int i = effectiveScrollPos - 1; i >= 0 && y > -lineHeight; i--)
            {
                var rows = GetWrappedRows(lines[i]);
                wrappedLinesCount++;
                wrappedRowsCount += rows.Count;

                for (int r = rows.Count - 1; r >= 0; r--)
                {
                    if (y > -lineHeight && y < logicalHeight)
                    {
                        visibleRows.Add((y, rows[r]));
                        if (rows[r].TotalWidth > maxRowWidth)
                            maxRowWidth = rows[r].TotalWidth;
                    }
                    y -= lineHeight;
                    if (y <= -lineHeight && i > 0)
                        break;
                }

                if (i == 0)
                    reachedTop = true;
            }

            topEdgeY = y + lineHeight;
        }

        CollectVisibleRows(_scrollOffsetY, out float topEdgeY, out bool reachedTop);
        if (reachedTop && _scrollOffsetY > 0f && topEdgeY > 0f)
        {
            float exactMaxY = Math.Max(0f, wrappedRowsCount * lineHeight * _zoom - viewHeight);
            if (_scrollOffsetY > exactMaxY)
            {
                _scrollOffsetY = exactMaxY;
                CollectVisibleRows(_scrollOffsetY, out topEdgeY, out reachedTop);
            }
        }

        if (reachedTop)
        {
            _maxScrollY = Math.Max(0f, wrappedRowsCount * lineHeight * _zoom - viewHeight);
        }
        else
        {
            float avgRowsPerLine = wrappedLinesCount > 0 ? (float)wrappedRowsCount / wrappedLinesCount : 1f;
            float estimatedTotalRows = effectiveScrollPos * Math.Max(1f, avgRowsPerLine);
            _maxScrollY = Math.Max(0f, estimatedTotalRows * lineHeight * _zoom - viewHeight);
        }

        _scrollOffsetY = Math.Clamp(_scrollOffsetY, 0f, _maxScrollY);

        var islandRowsList = new List<(float rowY, WrappedVisualRow row)>();
        float islandY = 0f;
        foreach (var islandLine in _console.HtmlIslandLines)
        {
            var rows = GetWrappedRows(islandLine);
            foreach (var row in rows)
            {
                if (islandY < logicalHeight)
                {
                    islandRowsList.Add((islandY, row));
                    if (row.TotalWidth > maxRowWidth)
                        maxRowWidth = row.TotalWidth;
                }
                islandY += lineHeight;
            }
        }

        _maxScrollX = Math.Max(0f, (maxRowWidth + padX * 2f - logicalWidth) * _zoom);
        if (_maxScrollX <= 1f)
            _scrollOffsetX = 0f;
        else
            _scrollOffsetX = Math.Clamp(_scrollOffsetX, 0f, _maxScrollX);

        float translateX = padX - (_scrollOffsetX / _zoom);

        canvas.Save();
        canvas.Scale(_zoom);
        canvas.ClipRect(new SKRect(0, 0, logicalWidth, logicalHeight));
        canvas.Translate(translateX, 0f);

        for (int idx = visibleRows.Count - 1; idx >= 0; idx--)
        {
            var (rowY, row) = visibleRows[idx];
            DrawVisualRow(canvas, row, rowY, lineHeight, translateX, canSelectButtons, intOnlyInput, activeGen);
            AppendRowText(row);
        }

        foreach (var (rowY, row) in islandRowsList)
        {
            DrawVisualRow(canvas, row, rowY, lineHeight, translateX, canSelectButtons, intOnlyInput, activeGen);
        }

        canvas.Restore();
    }

    private void AppendRowText(WrappedVisualRow row)
    {
        if (row.Segments.Count == 0)
        {
            _visibleRowTexts.Add(string.Empty);
            return;
        }

        var sb = new System.Text.StringBuilder();
        foreach (var seg in row.Segments)
        {
            if (!string.IsNullOrEmpty(seg.TextSlice))
                sb.Append(seg.TextSlice);
        }
        _visibleRowTexts.Add(sb.ToString());
    }

    private void DrawVisualRow(
        SKCanvas canvas,
        WrappedVisualRow row,
        float rowY,
        int lineHeight,
        float translateX,
        bool canSelectButtons,
        bool intOnlyInput,
        long activeGen)
    {
        foreach (var seg in row.Segments)
        {
            var button = seg.Button;
            bool isSelectable = canSelectButtons &&
                button.IsButton &&
                button.Generation == activeGen &&
                (!intOnlyInput || button.IsInteger);

            bool isPressed = isSelectable && ReferenceEquals(_pressedButton, button);
            bool isSelected = button.IsButton && (_console!.ButtonIsSelected(button) || isPressed);

            if (seg.Part is ConsoleStyledString css)
            {
                if (isPressed && seg.Width > 0f)
                {
                    canvas.DrawRoundRect(
                        new SKRect(seg.X - 2f, rowY + 1f, seg.X + seg.Width + 2f, rowY + lineHeight - 1f),
                        4f, 4f, _pressBgPaint);
                }

                DrawStyledString(canvas, css, seg.TextSlice, seg.X, rowY, seg.Width, isSelected);

                if (seg.Width > 0f && (button.IsButton || !string.IsNullOrEmpty(button.Title)))
                {
                    float hitX = seg.X + translateX;
                    _buttonRects.Add(new HitTarget(
                        new SKRect(hitX, rowY, hitX + seg.Width, rowY + lineHeight),
                        button,
                        isSelectable));
                }
            }
            else if (seg.Part is ConsoleImagePart image)
            {
                image.Draw(canvas, (int)seg.X, (int)rowY, isSelected);
                if (image.Width > 0 && (button.IsButton || !string.IsNullOrEmpty(button.Title)))
                {
                    float hitX = seg.X + translateX;
                    _buttonRects.Add(new HitTarget(
                        new SKRect(hitX, rowY + image.Top, hitX + image.Width, rowY + image.Bottom),
                        button,
                        isSelectable));
                }
            }
            else if (seg.Part is ConsoleRectangleShapePart rectangle)
            {
                rectangle.Draw(canvas, seg.X, rowY, isSelected);
                if (seg.Width > 0f && (button.IsButton || !string.IsNullOrEmpty(button.Title)))
                {
                    float hitX = seg.X + translateX;
                    _buttonRects.Add(new HitTarget(
                        new SKRect(hitX, rowY, hitX + seg.Width, rowY + lineHeight),
                        button,
                        isSelectable));
                }
            }
            else if (seg.Width > 0f && (button.IsButton || !string.IsNullOrEmpty(button.Title)))
            {
                float hitX = seg.X + translateX;
                _buttonRects.Add(new HitTarget(
                    new SKRect(hitX, rowY, hitX + seg.Width, rowY + lineHeight),
                    button,
                    isSelectable));
            }
        }
    }

    private void DrawStyledString(
        SKCanvas canvas,
        ConsoleStyledString css,
        string text,
        float x,
        float y,
        float width,
        bool isSelected)
    {
        if (string.IsNullOrEmpty(text) || css.Error)
            return;

        EngineFont font = css.Font;
        var typeface = GetTypeface(font);

        System.Drawing.Color sysColor = isSelected ? css.DisplayButtonColor : css.DisplayColor;

        _textPaint.Typeface = typeface;
        _textPaint.TextSize = font.SizeInPixels;
        _textPaint.Color = new SKColor(sysColor.R, sysColor.G, sysColor.B, sysColor.A);
        _textPaint.FakeBoldText = font.IsBold && typeface != null && !typeface.IsBold;

        float baseline = y + font.SizeInPixels;
        DrawTextWithCjkFallback(canvas, text, x, baseline, _textPaint);

        if (font.IsUnderline)
            canvas.DrawLine(x, baseline + 2, x + width, baseline + 2, _textPaint);
        if (font.IsStrikeout)
            canvas.DrawLine(x, y + font.SizeInPixels / 2f, x + width, y + font.SizeInPixels / 2f, _textPaint);
    }

    private float MeasureStyledText(string text, EngineFont font)
    {
        if (string.IsNullOrEmpty(text)) return 0f;

        var primary = GetTypeface(font);
        var fallback = GetCjkFallback();

        _measurePaint.Typeface = primary;
        _measurePaint.TextSize = font.SizeInPixels;
        _measurePaint.FakeBoldText = font.IsBold && primary != null && !primary.IsBold;

        if (fallback == null || primary == null || primary.ContainsGlyphs(text))
            return _measurePaint.MeasureText(text);

        float total = 0f;
        int runStart = 0;
        bool usingFallback = false;
        bool runStarted = false;

        void FlushRun(int endCharIdx)
        {
            if (!runStarted || endCharIdx <= runStart) return;
            string run = text.Substring(runStart, endCharIdx - runStart);
            _measurePaint.Typeface = usingFallback ? fallback : primary;
            total += _measurePaint.MeasureText(run);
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
        FlushRun(charIdx);

        _measurePaint.Typeface = primary;
        return total;
    }

    private void DrawTextWithCjkFallback(SKCanvas canvas, string text, float x, float baseline, SKPaint paint)
    {
        var primary = paint.Typeface;
        var fallback = GetCjkFallback();

        if (fallback == null || primary == null || primary.ContainsGlyphs(text))
        {
            canvas.DrawText(text, x, baseline, paint);
            return;
        }

        float cx = x;
        int runStart = 0;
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
        FlushRun(charIdx);

        paint.Typeface = primary;
    }

    private SKTypeface GetTypeface(EngineFont font)
    {
        var key = (font.FamilyName, font.SizeInPixels, font.IsBold, font.IsItalic);
        if (_typefaceCache.TryGetValue(key, out var cached))
            return cached;

        var weight = font.IsBold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal;
        var slant = font.IsItalic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright;

        SKTypeface? typeface = null;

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

        if (typeface == null && !string.IsNullOrEmpty(font.FamilyName))
            typeface = SKTypeface.FromFamilyName(font.FamilyName, weight, SKFontStyleWidth.Normal, slant);

        typeface ??= GetCjkFallback();

        typeface ??= SKTypeface.FromFamilyName("sans-serif", weight, SKFontStyleWidth.Normal, slant)
                  ?? SKTypeface.Default;

        _typefaceCache[key] = typeface;
        return typeface;
    }

    private SKTypeface? GetCjkFallback()
    {
        if (_cjkFallbackResolved) return _cjkFallback;
        _cjkFallbackResolved = true;

        const string cjkProbe = "あアー字";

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

    private void DrawScreenOverlays(global::Android.Graphics.Canvas canvas)
    {
        long now = SystemClock.UptimeMillis();
        float density = Resources?.DisplayMetrics?.Density ?? 2f;

        long rippleElapsed = now - _rippleStartMs;
        if (_rippleStartMs > 0 && rippleElapsed >= 0 && rippleElapsed < RippleDurationMs)
        {
            float t = (float)rippleElapsed / RippleDurationMs;
            float radius = (10f + 26f * t) * density;
            int alpha = (int)(130 * (1f - t));
            _overlayPaint.SetStyle(global::Android.Graphics.Paint.Style.Stroke);
            _overlayPaint.StrokeWidth = 2f * density;
            _overlayPaint.Color = global::Android.Graphics.Color.Argb(alpha, 155, 114, 216);
            canvas.DrawCircle(_rippleX, _rippleY, radius, _overlayPaint);
        }

        if (!string.IsNullOrEmpty(_hudText) && now < _hudHideAtMs)
        {
            long remaining = _hudHideAtMs - now;
            float alphaFactor = remaining < HudFadeMs ? (float)remaining / HudFadeMs : 1f;
            int bgAlpha = (int)(210 * alphaFactor);
            int textAlpha = (int)(255 * alphaFactor);

            float textWidth = _overlayTextPaint.MeasureText(_hudText);
            float padH = 14f * density;
            float boxW = textWidth + padH * 2f;
            float boxH = 30f * density;
            float cx = Width * 0.5f;
            float top = 14f * density;

            _hudRect.Set(cx - boxW * 0.5f, top, cx + boxW * 0.5f, top + boxH);

            _overlayPaint.SetStyle(global::Android.Graphics.Paint.Style.Fill);
            _overlayPaint.Color = global::Android.Graphics.Color.Argb(bgAlpha, 30, 15, 54);
            canvas.DrawRoundRect(_hudRect, 15f * density, 15f * density, _overlayPaint);

            _overlayPaint.SetStyle(global::Android.Graphics.Paint.Style.Stroke);
            _overlayPaint.StrokeWidth = 1f * density;
            _overlayPaint.Color = global::Android.Graphics.Color.Argb(bgAlpha, 108, 74, 182);
            canvas.DrawRoundRect(_hudRect, 15f * density, 15f * density, _overlayPaint);

            _overlayTextPaint.Color = global::Android.Graphics.Color.Argb(textAlpha, 255, 255, 255);
            var fm = _overlayTextPaint.GetFontMetrics()!;
            float textY = _hudRect.CenterY() - (fm.Ascent + fm.Descent) * 0.5f;
            canvas.DrawText(_hudText, cx, textY, _overlayTextPaint);
        }
    }

    private void ShowHud(string text)
    {
        _hudText = text;
        _hudHideAtMs = SystemClock.UptimeMillis() + HudDisplayMs;
        ScheduleAnimations();
        PostInvalidate();
    }

    private void TriggerRipple(float x, float y)
    {
        _rippleX = x;
        _rippleY = y;
        _rippleStartMs = SystemClock.UptimeMillis();
        ScheduleAnimations();
        PostInvalidate();
    }

    private void ScheduleAnimations()
    {
        _animHandler.RemoveCallbacks(_animRunnable);
        _animHandler.Post(_animRunnable);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return base.OnTouchEvent(e);

        _scaleDetector.OnTouchEvent(e);

        var action = e.ActionMasked;
        if (_scaleDetector.IsInProgress || action == MotionEventActions.PointerDown)
        {
            _pinchGestureActive = true;
            ClearPressedButton();
        }

        if (_pinchGestureActive)
        {
            _isScrolling = false;
            _overScroller.ForceFinished(true);
            _animHandler.RemoveCallbacks(_animRunnable);
            if (action == MotionEventActions.Up || action == MotionEventActions.Cancel)
            {
                _pinchGestureActive = false;
                _activePointerId = MotionEvent.InvalidPointerId;
                _velocityTracker?.Recycle();
                _velocityTracker = null;
                ScheduleAnimationsIfNeeded();
            }
            return true;
        }

        _gestureDetector.OnTouchEvent(e);

        _velocityTracker ??= VelocityTracker.Obtain();
        _velocityTracker?.AddMovement(e);

        switch (action)
        {
            case MotionEventActions.Down:
            {
                _overScroller.ForceFinished(true);
                _animHandler.RemoveCallbacks(_animRunnable);
                _velocityTracker?.Clear();
                _velocityTracker?.AddMovement(e);

                _activePointerId = e.GetPointerId(0);
                float x = e.GetX();
                float y = e.GetY();
                _downX = x;
                _downY = y;
                _lastTouchX = x;
                _lastTouchY = y;
                _isScrolling = false;
                _longPressTriggered = false;

                _pressedButton = FindSelectableButtonAt(x, y);
                if (_pressedButton != null)
                    MarkDirty();
                return true;
            }

            case MotionEventActions.Move:
            {
                int ptrIdx = e.FindPointerIndex(_activePointerId);
                if (ptrIdx < 0) return true;

                float x = e.GetX(ptrIdx);
                float y = e.GetY(ptrIdx);
                float dx = x - _lastTouchX;
                float dy = y - _lastTouchY;
                float touchSlop = 8f * (Resources?.DisplayMetrics?.Density ?? 2f);

                if (_isScrolling || MathF.Sqrt((x - _downX) * (x - _downX) + (y - _downY) * (y - _downY)) > touchSlop)
                {
                    if (!_isScrolling)
                    {
                        _isScrolling = true;
                        ClearPressedButton();
                    }

                    _scrollOffsetY = Math.Clamp(_scrollOffsetY - dy, 0f, _maxScrollY);
                    if (_maxScrollX > 1f)
                        _scrollOffsetX = Math.Clamp(_scrollOffsetX - dx, 0f, _maxScrollX);

                    _lastTouchX = x;
                    _lastTouchY = y;

                    long now = System.Environment.TickCount64;
                    if (now - _lastScrollInvalidateMs >= ScrollInvalidateIntervalMs)
                    {
                        _lastScrollInvalidateMs = now;
                        _skBitmapDirty = true;
                        PostInvalidate();
                    }
                }
                return true;
            }

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
            {
                int ptrIdx = e.FindPointerIndex(_activePointerId);
                float x = ptrIdx >= 0 ? e.GetX(ptrIdx) : e.GetX();
                float y = ptrIdx >= 0 ? e.GetY(ptrIdx) : e.GetY();

                ClearPressedButton();

                if (action == MotionEventActions.Up && !_isScrolling && !_longPressTriggered)
                {
                    HandleTap(x, y);
                }
                else if (_isScrolling)
                {
                    _velocityTracker?.ComputeCurrentVelocity(1000);
                    float vy = _velocityTracker?.GetYVelocity(_activePointerId) ?? 0f;
                    float vx = _maxScrollX > 1f ? (_velocityTracker?.GetXVelocity(_activePointerId) ?? 0f) : 0f;
                    if (Math.Abs(vy) > 50 || Math.Abs(vx) > 50)
                    {
                        _overScroller.ForceFinished(true);
                        _overScroller.Fling(
                            startX: (int)_scrollOffsetX, startY: (int)_scrollOffsetY,
                            velocityX: -(int)vx, velocityY: -(int)vy,
                            minX: 0, maxX: (int)_maxScrollX,
                            minY: 0, maxY: (int)_maxScrollY);
                        ScheduleAnimations();
                    }
                }

                _activePointerId = MotionEvent.InvalidPointerId;
                _velocityTracker?.Recycle();
                _velocityTracker = null;
                return true;
            }
        }

        return base.OnTouchEvent(e);
    }

    private void ClearPressedButton()
    {
        if (_pressedButton == null) return;
        _pressedButton = null;
        MarkDirty();
    }

    private void TickAnimations()
    {
        bool keepRunning = false;

        if (!_overScroller.IsFinished && _overScroller.ComputeScrollOffset())
        {
            float newY = Math.Clamp(_overScroller.CurrY, 0f, _maxScrollY);
            float newX = Math.Clamp(_overScroller.CurrX, 0f, _maxScrollX);
            if (Math.Abs(newY - _scrollOffsetY) > 0.5f || Math.Abs(newX - _scrollOffsetX) > 0.5f)
            {
                _scrollOffsetY = newY;
                _scrollOffsetX = newX;
                _skBitmapDirty = true;
            }
            if (!_overScroller.IsFinished)
                keepRunning = true;
        }

        long now = SystemClock.UptimeMillis();
        if ((_rippleStartMs > 0 && now - _rippleStartMs < RippleDurationMs) ||
            (!string.IsNullOrEmpty(_hudText) && now < _hudHideAtMs))
        {
            keepRunning = true;
        }
        else if (!string.IsNullOrEmpty(_hudText) && now >= _hudHideAtMs)
        {
            _hudText = null;
        }

        PostInvalidate();

        if (keepRunning)
            _animHandler.PostDelayed(_animRunnable, 16);
    }

    private void ScheduleAnimationsIfNeeded()
    {
        long now = SystemClock.UptimeMillis();
        if (!_overScroller.IsFinished ||
            (_rippleStartMs > 0 && now - _rippleStartMs < RippleDurationMs) ||
            (!string.IsNullOrEmpty(_hudText) && now < _hudHideAtMs))
        {
            ScheduleAnimations();
        }
    }

    private ConsoleButtonString? FindSelectableButtonAt(float screenX, float screenY)
    {
        if (_buttonRects.Count == 0) return null;

        float lx = screenX / _zoom;
        float ly = screenY / _zoom;

        // Pass 1: exact hit (reverse order so overlaid/island entries win).
        for (int i = _buttonRects.Count - 1; i >= 0; i--)
        {
            var entry = _buttonRects[i];
            if (!entry.IsSelectable) continue;
            if (entry.Bounds.Contains(lx, ly))
                return entry.Button;
        }

        // Pass 2: mobile touch forgiveness (4dp horizontal, 6dp vertical) picking nearest button.
        float density = Resources?.DisplayMetrics?.Density ?? 2f;
        float padX = (4f * density) / _zoom;
        float padY = (6f * density) / _zoom;

        ConsoleButtonString? best = null;
        float bestDistSq = float.MaxValue;

        for (int i = _buttonRects.Count - 1; i >= 0; i--)
        {
            var entry = _buttonRects[i];
            if (!entry.IsSelectable) continue;
            var r = entry.Bounds;
            if (lx < r.Left - padX || lx > r.Right + padX || ly < r.Top - padY || ly > r.Bottom + padY)
                continue;

            float clampedX = Math.Clamp(lx, r.Left, r.Right);
            float clampedY = Math.Clamp(ly, r.Top, r.Bottom);
            float dx = lx - clampedX;
            float dy = ly - clampedY;
            float distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = entry.Button;
            }
        }

        return best;
    }

    private string? FindTooltipAt(float screenX, float screenY)
    {
        float lx = screenX / _zoom;
        float ly = screenY / _zoom;
        for (int i = _buttonRects.Count - 1; i >= 0; i--)
        {
            var entry = _buttonRects[i];
            if (!string.IsNullOrEmpty(entry.Button.Title) && entry.Bounds.Contains(lx, ly))
                return entry.Button.Title;
        }
        return null;
    }

    private void OnLongPressAt(MotionEvent? e)
    {
        _longPressTriggered = true;
        ClearPressedButton();

        if (e != null)
        {
            string? tooltip = FindTooltipAt(e.GetX(), e.GetY());
            if (!string.IsNullOrEmpty(tooltip))
            {
                string formatted = tooltip.Replace("<br>", "\n");
                if (Context != null)
                {
                    new AlertDialog.Builder(Context)!
                        .SetMessage(formatted)!
                        .SetPositiveButton("OK", (_, _) => { })!
                        .Show();
                    return;
                }
            }
        }

        CopyVisibleTextToClipboard();
    }

    internal void CopyVisibleTextToClipboard()
    {
        if (_visibleRowTexts.Count == 0 && (_console?.DisplayLineList.Count ?? 0) == 0) return;

        var sb = new System.Text.StringBuilder();
        if (_visibleRowTexts.Count > 0)
        {
            foreach (string row in _visibleRowTexts)
                sb.AppendLine(row);
        }
        else if (_console?.DisplayLineList is { Count: > 0 } lines)
        {
            int start = Math.Max(0, lines.Count - 30);
            for (int i = start; i < lines.Count; i++)
                sb.AppendLine(lines[i].ToString());
        }

        var clipboard = (ClipboardManager?)Context?.GetSystemService(global::Android.Content.Context.ClipboardService);
        if (clipboard != null)
        {
            clipboard.PrimaryClip = ClipData.NewPlainText("Emuera", sb.ToString());
            Toast.MakeText(Context, "Text copied", ToastLength.Short)?.Show();
        }
    }

    private sealed class LongPressListener(GameSurfaceView owner) : Java.Lang.Object, GestureDetector.IOnGestureListener
    {
        public bool OnDown(MotionEvent? e) => false;
        public bool OnFling(MotionEvent? e1, MotionEvent? e2, float vX, float vY) => false;
        public void OnLongPress(MotionEvent? e) => owner.OnLongPressAt(e);
        public bool OnScroll(MotionEvent? e1, MotionEvent? e2, float dX, float dY) => false;
        public void OnShowPress(MotionEvent? e) { }
        public bool OnSingleTapUp(MotionEvent? e) => false;
    }

    private sealed class PinchZoomListener(GameSurfaceView owner) : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        public override bool OnScale(ScaleGestureDetector detector)
        {
            float previousZoom = owner._zoom;
            float nextZoom = Math.Clamp(previousZoom * detector.ScaleFactor, MinZoom, MaxZoom);
            if (Math.Abs(nextZoom - previousZoom) > 0.002f)
            {
                owner._zoom = nextZoom;
                owner._scrollOffsetY = Math.Max(0f, owner._scrollOffsetY * (nextZoom / previousZoom));
                if (owner._textWrapEnabled)
                    owner._scrollOffsetX = 0f;
                owner._wrapCache.Clear();
                owner._cachedWrapWidthPx = -1;
                owner._skBitmapDirty = true;
                owner.ShowHud($"{Math.Round(nextZoom * 100)}%");
                owner.ViewSettingsChanged?.Invoke(owner._zoom, owner._textWrapEnabled);
                owner.PostInvalidate();
            }
            return true;
        }
    }

    private void HandleTap(float screenX, float screenY)
    {
        if (_console == null) return;

        TriggerRipple(screenX, screenY);
        PerformHapticFeedback(FeedbackConstants.VirtualKey);

        float lx = screenX / _zoom;
        float ly = screenY / _zoom;

        bool isRightClick = _rightClickMode;
        if (isRightClick)
        {
            _rightClickMode = false;
            RightClickModeChanged?.Invoke(false);
        }

        ConsoleButtonString? hitButton = isRightClick ? null : FindSelectableButtonAt(screenX, screenY);

        _console.Dispatch(() =>
        {
            if (isRightClick)
            {
                if (_console.IsWaitingPrimitive)
                {
                    var pt = new System.Drawing.Point((int)lx, (int)ly);
                    _console.MoveMouse(pt);
                    _console.MouseDown(pt, MouseButtonRight);
                }
                else
                {
                    _console.PressEnterKey(true, "", true);
                }
                return;
            }

            if (_console.IsWaitingEnterKey)
            {
                _console.PressEnterKey(false, "", true);
                return;
            }

            if (_console.IsWaitingPrimitive)
            {
                var pt = new System.Drawing.Point((int)lx, (int)ly);
                _console.MoveMouse(pt);
                _console.MouseDown(pt, MouseButtonLeft);
                return;
            }

            if (hitButton != null && hitButton.Generation == _console.LastButtonGeneration)
            {
                bool intRequired = _console.inputReq != null &&
                    (_console.inputReq.InputType == InputType.IntValue || _console.inputReq.InputType == InputType.IntButton);
                if (!intRequired || hitButton.IsInteger)
                {
                    string value = hitButton.IsInteger ? hitButton.Input.ToString() : hitButton.Inputs;
                    _console.PressEnterKey(false, value, true);
                    return;
                }
            }

            if (_console.IsWaintingInputWithMouse)
            {
                var pt = new System.Drawing.Point((int)lx, (int)ly);
                _console.MoveMouse(pt);
                _console.MouseDown(pt, MouseButtonLeft);
            }
        });
    }

    /// <summary>Called by AndroidConsoleHost.ScrollToBottom or nav bar to reset scroll to latest output.</summary>
    public void ScrollToBottom()
    {
        _overScroller.ForceFinished(true);
        _animHandler.RemoveCallbacks(_animRunnable);
        _scrollOffsetY = 0f;
        _scrollOffsetX = 0f;
        _skBitmapDirty = true;
        PostInvalidate();
        ScheduleAnimationsIfNeeded();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animHandler.RemoveCallbacks(_animRunnable);
            _velocityTracker?.Recycle();
            _velocityTracker = null;
            _overScroller.Dispose();
            _textPaint.Dispose();
            _measurePaint.Dispose();
            _pressBgPaint.Dispose();
            _overlayPaint.Dispose();
            _overlayTextPaint.Dispose();
            _androidBitmap?.Dispose();
            _cjkFallback?.Dispose();
            foreach (var tf in _typefaceCache.Values)
                tf?.Dispose();
            _typefaceCache.Clear();
            _wrapCache.Clear();
        }
        base.Dispose(disposing);
    }
}
