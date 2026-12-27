using Avalonia.Controls;
using Avalonia.Media;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Shows the Windows sign-in policy independently of the current tunnel and tray preferences.</summary>
public partial class SignInSettingsWindow : Window
{
    private readonly Func<Task<ManagedSignInState>> _read;
    private readonly Func<bool, Task<ManagedSignInState>> _set;
    private readonly Func<Task<bool>> _confirm;
    private ManagedSignInState _state = ManagedSignInState.Unavailable;
    private bool _busy;

    public SignInSettingsWindow() : this(ManagedSignIn.ReadAsync, ManagedSignIn.SetAsync) { }

    internal SignInSettingsWindow(Func<Task<ManagedSignInState>> read, Func<bool, Task<ManagedSignInState>> set,
        Func<Task<bool>>? confirm = null)
    {
        InitializeComponent();
        _read = read;
        _set = set;
        _confirm = confirm ?? (() => ConfirmationDialog.ShowAsync(this,
            Pick("Enable auto-connect?", "开启登录自动连接？"), StartupImpact, Pick("Enable", "确认开启")));
        DismissButton.Content = Pick("Close", "关闭窗口");
        DismissButton.Click += (_, _) => Close();
        RefreshButton.Click += async (_, _) => await RefreshStateAsync();
        ChangeButton.Click += async (_, _) => await ChangeAsync();
        Opened += async (_, _) => await RefreshStateAsync();
    }

    private void Display(ManagedSignInState state)
    {
        _state = state;
        var (status, details, color) = state switch
        {
            ManagedSignInState.Enabled => (Pick("On", "已开启"),
                Pick("Rovia will connect automatically.", "下次登录时，Rovia 将自动连接。"), "#83E8C0"),
            ManagedSignInState.Disabled => (Pick("Off", "已关闭"),
                Pick("Manual connection only. This is the default.", "仅手动连接。默认关闭自动连接。"), "#8CDEFF"),
            ManagedSignInState.Inconsistent => (Pick("Check startup settings", "启动配置不一致"),
                Pick("Some startup entries may still run. Turn off auto-connect to prevent takeover.",
                    "部分启动项可能仍会运行。请关闭自动连接，防止登录时接管网络。"), "#FFCD77"),
            _ => (Pick("Status unavailable", "无法确认状态"),
                Pick("Check the Windows installation and permissions, then refresh.",
                    "请检查 Windows 安装组件和权限，再刷新状态。"), "#FFBEA6")
        };
        StateLabel.Text = status;
        StateLabel.Foreground = Brush.Parse(color);
        Details.Text = details;
        ChangeButton.Content = state == ManagedSignInState.Disabled
            ? Pick("Enable auto-connect…", "开启自动连接…")
            : Pick("Disable auto-connect", "关闭自动连接");
        ChangeButton.IsVisible = state != ManagedSignInState.Unavailable;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RefreshButton.IsEnabled = !busy;
        ChangeButton.IsEnabled = !busy && _state != ManagedSignInState.Unavailable;
    }

    private async Task<ManagedSignInState> ReadStateAsync()
    {
        try { return await _read(); }
        catch (Exception) { return ManagedSignInState.Unavailable; }
    }

    internal async Task RefreshStateAsync()
    {
        if (_busy) return;
        SetBusy(true);
        Problem.IsVisible = ChangeButton.IsVisible = false;
        StateLabel.Text = Pick("Checking…", "正在检查…");
        Details.Text = "";
        try { Display(await ReadStateAsync()); }
        finally { SetBusy(false); }
    }

    internal async Task ChangeAsync()
    {
        if (_busy || _state == ManagedSignInState.Unavailable) return;
        // An incomplete setup can only be turned off, never silently repaired by enabling it.
        bool enable = _state == ManagedSignInState.Disabled;
        SetBusy(true);
        Problem.IsVisible = false;
        try
        {
            if (enable && !await _confirm()) return;
            if (!IsVisible) return;
            Details.Text = Pick("Waiting for Windows confirmation…", "正在等待 Windows 确认…");
            ManagedSignInState actual;
            try { actual = await _set(enable); }
            catch (Exception) { actual = await ReadStateAsync(); }
            Display(actual);
            if (actual != (enable ? ManagedSignInState.Enabled : ManagedSignInState.Disabled))
            {
                Problem.Text = Pick("The change was not confirmed. Refresh to check the current setting.",
                    "未确认更改成功，请刷新查看实际设置。");
                Problem.IsVisible = true;
            }
        }
        finally { SetBusy(false); }
    }
}
