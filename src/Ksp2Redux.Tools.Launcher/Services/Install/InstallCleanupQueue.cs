using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

/// <summary>Owns committed payload cleanup for the lifetime of the launcher window.</summary>
public sealed class InstallCleanupQueue(ILogService log)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Task> _pending = new();
    private Task _tail = Task.CompletedTask;

    /// <summary>Get the current queue completion task for window close and launcher replacement.</summary>
    public Task Completion
    {
        get
        {
            lock (_gate)
                return _tail;
        }
    }

    internal bool Enqueue(Guid installationId, Action work)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(installationId, out Task? current) && !current.IsCompleted)
                return false;
            Task previous = _tail;
            _tail = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                try
                {
                    work();
                }
                catch (Exception failure)
                {
                    try
                    {
                        log.Error($"Payload cleanup for installation {installationId} did not finish. Recovery evidence was retained.", failure);
                    }
                    catch (Exception)
                    {
                        // A broken log must not fault the queue. Later jobs already own open files.
                    }
                }
            });
            _pending[installationId] = _tail;
            return true;
        }
    }

    internal Task ForInstallation(Guid installationId)
    {
        lock (_gate)
            return _pending.GetValueOrDefault(installationId) ?? Task.CompletedTask;
    }

    internal void ChangeProfileRoots(Action change)
    {
        lock (_gate)
        {
            // A profile change can claim a directory that a committed job has inventoried for deletion.
            if (!_tail.IsCompleted)
                throw LocalizationService.Default.Message("Install.Cleanup.ProfileBusy")
                    .ToException(message => new IOException(message));
            change();
        }
    }

    /// <summary>Wait for all committed work, including work queued during the wait.</summary>
    public async Task DrainAsync()
    {
        while (true)
        {
            Task observed = Completion;
            await observed.ConfigureAwait(false);
            if (ReferenceEquals(observed, Completion))
                return;
        }
    }
}
