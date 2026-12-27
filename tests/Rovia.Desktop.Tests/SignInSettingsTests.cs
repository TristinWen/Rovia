using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;

namespace Rovia.Desktop.Tests;

/// <summary>Use only injected callbacks. These checks never inspect or mutate Windows startup.</summary>
public sealed class SignInSettingsTests
{
    [AvaloniaFact]
    public async Task StartupSettingsRemainReadOnlyUntilEnableIsConfirmed()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        var actual = ManagedSignInState.Disabled;
        var writes = new List<bool>();
        bool allow = false;
        int confirmations = 0;
        var window = new SignInSettingsWindow(() => Task.FromResult(actual),
            enabled =>
            {
                writes.Add(enabled);
                actual = enabled ? ManagedSignInState.Enabled : ManagedSignInState.Disabled;
                return Task.FromResult(actual);
            }, () => { confirmations++; return Task.FromResult(allow); });
        try
        {
            window.Show();
            Assert.Equal("已关闭", window.StateLabel.Text);
            Assert.True(window.ChangeButton.IsEnabled);
            await window.RefreshStateAsync();
            Assert.Empty(writes);
            Assert.Equal(0, confirmations);
            window.ChangeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, confirmations);
            Assert.Empty(writes);

            allow = true;
            await window.ChangeAsync();
            Assert.Equal("已开启", window.StateLabel.Text);
            Assert.True(Assert.Single(writes));
            await window.ChangeAsync();
            Assert.Equal("已关闭", window.StateLabel.Text);
            Assert.Equal(new[] { true, false }, writes);
            Assert.Equal(2, confirmations);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task IncompletePolicyCanOnlyBeDisabledAndUnknownStatusCannotBeChanged()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        var actual = ManagedSignInState.Unavailable;
        var writes = new List<bool>();
        var window = new SignInSettingsWindow(() => Task.FromResult(actual),
            enabled => { writes.Add(enabled); return Task.FromResult(ManagedSignInState.Disabled); },
            () => throw new InvalidOperationException("Unexpected enable prompt"));
        try
        {
            window.Show();
            Assert.Equal("Status unavailable", window.StateLabel.Text);
            Assert.False(window.ChangeButton.IsEnabled);
            await window.ChangeAsync();
            Assert.Empty(writes);
            actual = ManagedSignInState.Inconsistent;
            await window.RefreshStateAsync();
            Assert.Equal("Disable auto-connect", window.ChangeButton.Content);
            await window.ChangeAsync();
            Assert.False(Assert.Single(writes));
            Assert.Equal("Off", window.StateLabel.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RejectedAdminRequestRechecksPolicyWithoutParallelWrites()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        int reads = 0, writes = 0;
        var prompt = new TaskCompletionSource<ManagedSignInState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new SignInSettingsWindow(
            () => { reads++; return Task.FromResult(ManagedSignInState.Enabled); },
            _ => { writes++; return prompt.Task; });
        try
        {
            window.Show();
            Task changing = window.ChangeAsync();
            Assert.False(window.ChangeButton.IsEnabled);
            await window.ChangeAsync();
            await window.RefreshStateAsync();
            prompt.SetException(new OperationCanceledException());
            await changing;
            Assert.Equal(2, reads);
            Assert.Equal(1, writes);
            Assert.Equal("On", window.StateLabel.Text);
            Assert.True(window.Problem.IsVisible);
            Assert.True(window.ChangeButton.IsEnabled);
        }
        finally { window.Close(); }
    }
}
