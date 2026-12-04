using Android.App;
using Android.Content.Res;
using Android.Views;

namespace Emuera.Android.Platform;

public abstract class ImmersiveActivity : Activity
{
    protected void SetImmersiveContentView(View content)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            Window!.SetDecorFitsSystemWindows(false);
            content.SetOnApplyWindowInsetsListener(new ContentInsetsListener());
        }

        SetContentView(content);
        HideNavigationBar();
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) HideNavigationBar();
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        HideNavigationBar();
    }

    private void HideNavigationBar()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var controller = Window?.InsetsController;
            if (controller == null) return;
            controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            controller.Hide(WindowInsets.Type.NavigationBars());
            return;
        }

#pragma warning disable CS0618 // Android 5–10 use the decor view flags for immersive mode.
        if (Window?.DecorView is { } decor)
            decor.SystemUiVisibility = (StatusBarVisibility)(SystemUiFlags.LayoutHideNavigation |
                SystemUiFlags.HideNavigation | SystemUiFlags.ImmersiveSticky);
#pragma warning restore CS0618
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android30.0")]
    private sealed class ContentInsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            var safe = insets.GetInsets(WindowInsets.Type.StatusBars() |
                WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
            view.SetPadding(safe.Left, safe.Top, safe.Right, safe.Bottom);
            return insets;
        }
    }
}
