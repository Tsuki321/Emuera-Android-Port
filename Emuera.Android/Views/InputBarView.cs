using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using MinorShift.Emuera.GameView;

namespace Emuera.Android.Views;

/// <summary>
/// Bottom navigation and input bar for the ERA game console.
/// Provides a scrollable quick-action toolbar (zoom, text wrap, skip, right-click, numpad toggle,
/// scroll-to-bottom, hide), a compact text input row with OK button, and a collapsible 0–9 numpad.
/// </summary>
public class InputBarView : LinearLayout
{
    private readonly EditText _editText;
    private readonly LinearLayout _numRow;
    private readonly Button _rightClickBtn;
    private readonly Button _zoomLabelBtn;
    private readonly Button _wrapBtn;
    private readonly Button _numpadToggleBtn;
    private EmueraConsole? _console;
    private bool _numpadVisible;

    public Func<bool>? ToggleRightClickModeFunc { get; set; }
    public Action? ZoomInAction { get; set; }
    public Action? ZoomOutAction { get; set; }
    public Action? ResetZoomAction { get; set; }
    public Func<bool>? ToggleTextWrapAction { get; set; }
    public Action? SkipAction { get; set; }
    public Action? ScrollToBottomAction { get; set; }
    public Action<bool>? NumpadVisibilityChanged { get; set; }
    internal Action? HideControlsAction { get; set; }

    public InputBarView(Context context) : base(context)
    {
        Orientation = global::Android.Widget.Orientation.Vertical;
        SetBackgroundColor(Color.ParseColor("#160B28"));

        // Top 1dp divider
        var divider = new View(context);
        divider.SetBackgroundColor(Color.ParseColor("#4A2E8A"));
        AddView(divider, new LayoutParams(LayoutParams.MatchParent, Math.Max(1, DpToPx(context, 1))));

        var inner = new LinearLayout(context)
        {
            Orientation = global::Android.Widget.Orientation.Vertical,
        };
        int padH = DpToPx(context, 6);
        int padV = DpToPx(context, 5);
        inner.SetPadding(padH, padV, padH, padV);

        // ── 1. Compact action toolbar (scrollable tools + pinned hide button) ──
        var toolbarContainer = new LinearLayout(context)
        {
            Orientation = global::Android.Widget.Orientation.Horizontal,
        };
        toolbarContainer.SetGravity(GravityFlags.CenterVertical);

        var toolbarScroll = new HorizontalScrollView(context)
        {
            HorizontalScrollBarEnabled = false,
        };
        var toolbar = new LinearLayout(context)
        {
            Orientation = global::Android.Widget.Orientation.Horizontal,
        };
        toolbar.SetGravity(GravityFlags.CenterVertical);

        int btnHeight = DpToPx(context, 32);
        int btnGap = DpToPx(context, 3);

        LayoutParams ToolParams()
        {
            var lp = new LayoutParams(LayoutParams.WrapContent, btnHeight);
            lp.MarginEnd = btnGap;
            return lp;
        }

        var zoomOutBtn = CreateToolButton(context, "−", "Zoom out", 30);
        zoomOutBtn.Click += (_, _) => ZoomOutAction?.Invoke();
        toolbar.AddView(zoomOutBtn, ToolParams());

        _zoomLabelBtn = CreateToolButton(context, "100%", "Reset zoom", 42);
        _zoomLabelBtn.Click += (_, _) => ResetZoomAction?.Invoke();
        toolbar.AddView(_zoomLabelBtn, ToolParams());

        var zoomInBtn = CreateToolButton(context, "+", "Zoom in", 30);
        zoomInBtn.Click += (_, _) => ZoomInAction?.Invoke();
        toolbar.AddView(zoomInBtn, ToolParams());

        _wrapBtn = CreateToolButton(context, "Wrap", "Toggle text wrap", 40);
        _wrapBtn.Click += (_, _) =>
        {
            bool enabled = ToggleTextWrapAction?.Invoke() ?? true;
            UpdateWrapButtonVisual(enabled);
        };
        toolbar.AddView(_wrapBtn, ToolParams());

        var skipBtn = CreateToolButton(context, "≫", "Skip text", 30);
        skipBtn.Click += (_, _) => SkipAction?.Invoke();
        toolbar.AddView(skipBtn, ToolParams());

        _rightClickBtn = CreateToolButton(context, "R", "Right click mode", 30);
        _rightClickBtn.SetTypeface(null, TypefaceStyle.Bold);
        _rightClickBtn.Click += (_, _) =>
        {
            bool active = ToggleRightClickModeFunc?.Invoke() ?? false;
            UpdateRightClickButtonVisual(active);
        };
        toolbar.AddView(_rightClickBtn, ToolParams());

        _numpadToggleBtn = CreateToolButton(context, "123", "Toggle numpad", 34);
        _numpadToggleBtn.Click += (_, _) =>
        {
            SetNumpadVisible(!_numpadVisible);
            NumpadVisibilityChanged?.Invoke(_numpadVisible);
        };
        toolbar.AddView(_numpadToggleBtn, ToolParams());

        var bottomBtn = CreateToolButton(context, "↓", "Scroll to bottom", 30);
        bottomBtn.Click += (_, _) => ScrollToBottomAction?.Invoke();
        toolbar.AddView(bottomBtn, new LayoutParams(LayoutParams.WrapContent, btnHeight));

        toolbarScroll.AddView(toolbar, new ViewGroup.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        toolbarContainer.AddView(toolbarScroll, new LayoutParams(0, LayoutParams.WrapContent, 1f));

        var hideBtn = CreateToolButton(context, "▾", "Hide controls", 30);
        var hideParams = new LayoutParams(LayoutParams.WrapContent, btnHeight)
        {
            MarginStart = DpToPx(context, 4),
        };
        hideBtn.Click += (_, _) => HideControlsAction?.Invoke();
        toolbarContainer.AddView(hideBtn, hideParams);

        var toolbarParams = new LayoutParams(LayoutParams.MatchParent, DpToPx(context, 38));
        toolbarParams.BottomMargin = DpToPx(context, 4);
        inner.AddView(toolbarContainer, toolbarParams);

        // ── 2. Compact text input row ──────────────────────────────────────
        var textRow = new LinearLayout(context)
        {
            Orientation = global::Android.Widget.Orientation.Horizontal,
        };
        textRow.SetGravity(GravityFlags.CenterVertical);

        _editText = new EditText(context)
        {
            Hint = "Type input…",
            InputType = global::Android.Text.InputTypes.ClassText,
            ImeOptions = ImeAction.Done,
        };
        _editText.SetHintTextColor(Color.ParseColor("#998AB5"));
        _editText.SetTextColor(Color.White);
        _editText.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 14f);
        _editText.SetBackgroundResource(Resource.Drawable.bg_input);
        int fieldPadH = DpToPx(context, 12);
        int fieldPadV = DpToPx(context, 8);
        _editText.SetPadding(fieldPadH, fieldPadV, fieldPadH, fieldPadV);

        var editParams = new LayoutParams(0, LayoutParams.WrapContent, 1f)
        {
            MarginEnd = DpToPx(context, 6),
        };
        textRow.AddView(_editText, editParams);

        var submitBtn = new Button(context)
        {
            Text = "OK",
            ContentDescription = "OK",
        };
        submitBtn.SetAllCaps(false);
        submitBtn.SetMinWidth(0);
        submitBtn.SetMinimumWidth(0);
        submitBtn.SetTextColor(Color.White);
        submitBtn.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 13f);
        submitBtn.SetBackgroundResource(Resource.Drawable.bg_submit_btn);
        submitBtn.SetPadding(DpToPx(context, 16), 0, DpToPx(context, 16), 0);
        submitBtn.StateListAnimator = null;
        var submitParams = new LayoutParams(LayoutParams.WrapContent, DpToPx(context, 38));
        textRow.AddView(submitBtn, submitParams);

        inner.AddView(textRow, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        // ── 3. Collapsible quick numpad row (0–9) ──────────────────────────
        _numRow = new LinearLayout(context)
        {
            Orientation = global::Android.Widget.Orientation.Horizontal,
        };
        _numRow.SetPadding(0, DpToPx(context, 5), 0, 0);

        for (int digit = 0; digit <= 9; digit++)
        {
            int d = digit;
            var btn = new Button(context)
            {
                Text = d.ToString(),
                ContentDescription = d.ToString(),
            };
            btn.SetAllCaps(false);
            btn.SetMinWidth(0);
            btn.SetMinimumWidth(0);
            btn.SetPadding(0, 0, 0, 0);
            btn.SetTextColor(Color.ParseColor("#CCB8EC"));
            btn.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 13f);
            btn.SetBackgroundResource(Resource.Drawable.bg_num_btn);
            btn.StateListAnimator = null;

            var btnParams = new LayoutParams(0, DpToPx(context, 36), 1f);
            btnParams.SetMargins(2, 0, 2, 0);
            btn.Click += (_, _) => SubmitInput(d.ToString());
            _numRow.AddView(btn, btnParams);
        }

        inner.AddView(_numRow, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        AddView(inner, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        // ── Submit on OK button or IME action ─────────────────────────────
        submitBtn.Click += (_, _) => SubmitCurrentText();

        _editText.EditorAction += (_, args) =>
        {
            if (args.ActionId == ImeAction.Done)
            {
                SubmitCurrentText();
                args.Handled = true;
            }
        };

        UpdateViewSettings(1.0f, true);
        SetNumpadVisible(false);
    }

    private static Button CreateToolButton(Context context, string text, string contentDescription, int minWidthDp)
    {
        var btn = new Button(context)
        {
            Text = text,
            ContentDescription = contentDescription,
        };
        btn.SetAllCaps(false);
        btn.SetMinWidth(DpToPx(context, minWidthDp));
        btn.SetMinimumWidth(DpToPx(context, minWidthDp));
        btn.SetMinHeight(0);
        btn.SetMinimumHeight(0);
        btn.SetPadding(DpToPx(context, 5), 0, DpToPx(context, 5), 0);
        btn.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 11.5f);
        btn.SetTextColor(Color.ParseColor("#E4D8FA"));
        btn.StateListAnimator = null;
        btn.Background = CreatePillDrawable(context, "#2B1A47", "#4A2E8A");
        return btn;
    }

    private static GradientDrawable CreatePillDrawable(Context context, string fillHex, string strokeHex)
    {
        var drawable = new GradientDrawable();
        drawable.SetCornerRadius(DpToPx(context, 8));
        drawable.SetColor(Color.ParseColor(fillHex));
        drawable.SetStroke(Math.Max(1, DpToPx(context, 1)), Color.ParseColor(strokeHex));
        return drawable;
    }

    /// <summary>Updates the zoom label and wrap button appearance.</summary>
    public void UpdateViewSettings(float zoom, bool textWrapEnabled)
    {
        _zoomLabelBtn.Text = $"{Math.Round(zoom * 100)}%";
        UpdateWrapButtonVisual(textWrapEnabled);
    }

    private void UpdateWrapButtonVisual(bool enabled)
    {
        if (Context == null) return;
        _wrapBtn.Background = CreatePillDrawable(
            Context,
            enabled ? "#6C4AB6" : "#2B1A47",
            enabled ? "#9B72D8" : "#4A2E8A");
        _wrapBtn.SetTextColor(Color.ParseColor(enabled ? "#FFFFFF" : "#998AB5"));
    }

    /// <summary>Shows or hides the quick 0–9 numpad row.</summary>
    public void SetNumpadVisible(bool visible)
    {
        _numpadVisible = visible;
        _numRow.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
        if (Context != null)
        {
            _numpadToggleBtn.Background = CreatePillDrawable(
                Context,
                visible ? "#6C4AB6" : "#2B1A47",
                visible ? "#9B72D8" : "#4A2E8A");
            _numpadToggleBtn.SetTextColor(Color.ParseColor(visible ? "#FFFFFF" : "#E4D8FA"));
        }
    }

    /// <summary>
    /// Updates the right-click toggle button's visual to reflect the current mode.
    /// </summary>
    public void UpdateRightClickButtonVisual(bool active)
    {
        if (Context != null)
        {
            _rightClickBtn.Background = CreatePillDrawable(
                Context,
                active ? "#3D2412" : "#2B1A47",
                active ? "#FF8C00" : "#4A2E8A");
        }
        _rightClickBtn.SetTextColor(active
            ? Color.ParseColor("#FF8C00")
            : Color.ParseColor("#E4D8FA"));
    }

    /// <summary>Attach the engine console so that submit calls reach the engine.</summary>
    internal void SetConsole(EmueraConsole console)
    {
        _console = console;
    }

    internal void RequestFocusForInput()
    {
        _editText.Post(() =>
        {
            if (!IsShown) return;
            _editText.RequestFocus();
            var imm = (InputMethodManager?)Context?.GetSystemService(global::Android.Content.Context.InputMethodService);
            imm?.ShowSoftInput(_editText, ShowFlags.Implicit);
        });
    }

    internal void DismissKeyboard()
    {
        if (_editText.WindowToken is { } token)
        {
            var input = (InputMethodManager?)Context?.GetSystemService(global::Android.Content.Context.InputMethodService);
            input?.HideSoftInputFromWindow(token, HideSoftInputFlags.None);
        }
        _editText.ClearFocus();
    }

    private void SubmitCurrentText()
    {
        string val = _editText.Text ?? "";
        _editText.Text = "";
        SubmitInput(val);
    }

    private void SubmitInput(string value)
    {
        _console?.Dispatch(() => _console.PressEnterKey(false, value, false));
    }

    private static int DpToPx(Context ctx, float dp) =>
        (int)(dp * ctx.Resources!.DisplayMetrics!.Density + 0.5f);
}
