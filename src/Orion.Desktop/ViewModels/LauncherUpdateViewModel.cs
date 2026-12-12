using CommunityToolkit.Mvvm.ComponentModel;
using Orion.Desktop.I18n;
using Orion.Infrastructure.Releases;

namespace Orion.Desktop.ViewModels;

/// <summary>Background check for a newer Orion release; installing it is a separate, explicit step.</summary>
public partial class LauncherUpdateViewModel(Localizer text, LauncherInstallation installation,
    Func<CancellationToken, Task<LauncherUpdate>> check) : ObservableObject
{
    private CancellationTokenSource? cancellation;
    private Task pending = Task.CompletedTask;
    private bool started;
    private bool failed;
    private bool completed;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Status))] private bool isChecking;
    public LauncherUpdate? Update { get; private set; }
    public bool HasUpdate => Update?.Available == true;
    public bool CanInstall => HasUpdate && installation.CanUpdate;
    public bool IsManaged => HasUpdate && !installation.CanUpdate;
    public string ActionLabel => CanInstall ? text["LauncherUpdateInstall"] : text["LauncherUpdateOpen"];
    public string Status
    {
        get
        {
            if (IsChecking) return text["LauncherUpdateChecking"];
            if (HasUpdate)
                return string.Format(text[installation.CanUpdate ? "LauncherUpdateAvailable" : "LauncherUpdateManaged"], Update!.Latest, Update.Current);
            if (failed) return text["LauncherUpdateFailed"];
            return completed ? text["LauncherUpToDate"] : "";
        }
    }

    public Task CheckOnStartupAsync(bool enabled)
    {
        if (started) return pending;
        started = true;
        return enabled ? CheckNowAsync() : pending;
    }

    public Task CheckNowAsync()
    {
        if (IsChecking) return pending;
        var source = cancellation = new();
        return pending = CheckAsync(source);
    }

    private async Task CheckAsync(CancellationTokenSource source)
    {
        IsChecking = true; failed = false;
        try
        {
            var result = await check(source.Token);
            source.Token.ThrowIfCancellationRequested();
            Update = result; completed = true;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception) { failed = true; }
        finally
        {
            if (ReferenceEquals(cancellation, source)) cancellation = null;
            source.Dispose();
            IsChecking = false;
            RefreshLabels();
        }
    }

    public void Cancel() => cancellation?.Cancel();
    public async Task StopAsync() { started = true; Cancel(); await pending; }
    public void RefreshLabels()
    {
        foreach (var name in new[] { nameof(Status), nameof(HasUpdate), nameof(CanInstall), nameof(IsManaged), nameof(ActionLabel) })
            OnPropertyChanged(name);
    }
}
