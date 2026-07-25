using NINA.Core.Utility;
using NINA.WPF.Base.Interfaces.Mediator;

namespace AstronomyCloud.NinaPlugin;

internal interface INinaCaptureSink
{
    Task<bool> PersistAsync(NinaCaptureDescriptor capture, CancellationToken cancellationToken);
}

internal sealed class NinaImageSaveListener : IDisposable
{
    private readonly IImageSaveMediator imageSaveMediator;
    private readonly INinaCaptureSink sink;
    private readonly Func<bool> acceptsCaptures;
    private readonly Action<string> reportError;
    private readonly object pendingGate = new();
    private readonly HashSet<Task> pending = [];
    private bool listening;
    private bool shuttingDown;

    public NinaImageSaveListener(
        IImageSaveMediator imageSaveMediator,
        INinaCaptureSink sink,
        Func<bool> acceptsCaptures,
        Action<string> reportError)
    {
        this.imageSaveMediator = imageSaveMediator;
        this.sink = sink;
        this.acceptsCaptures = acceptsCaptures;
        this.reportError = reportError;
    }

    public void Start()
    {
        lock (pendingGate)
        {
            if (listening || shuttingDown)
            {
                return;
            }

            imageSaveMediator.ImageSaved += OnImageSaved;
            listening = true;
        }

        Logger.Info("[Astronomy Cloud] Listening for completed N.I.N.A. captures.");
    }

    public void Stop()
    {
        lock (pendingGate)
        {
            if (!listening)
            {
                shuttingDown = true;
                return;
            }

            imageSaveMediator.ImageSaved -= OnImageSaved;
            listening = false;
            shuttingDown = true;
        }

        Logger.Info("[Astronomy Cloud] Capture listener stopped.");
    }

    public async Task FlushAsync(TimeSpan timeout)
    {
        Stop();

        Task[] snapshot;
        lock (pendingGate)
        {
            snapshot = pending.ToArray();
        }

        if (snapshot.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(snapshot).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Logger.Warning("[Astronomy Cloud] Timed out while persisting the final capture queue entries.");
        }
    }

    private void OnImageSaved(object? sender, ImageSavedEventArgs image)
    {
        Task persistence;
        try
        {
            lock (pendingGate)
            {
                if (shuttingDown || !acceptsCaptures())
                {
                    return;
                }

                var capture = NinaCaptureMetadata.FromEvent(image);
                persistence = Task.Run(
                    async () =>
                    {
                        try
                        {
                            if (await sink.PersistAsync(capture, CancellationToken.None)
                                    .ConfigureAwait(false))
                            {
                                Logger.Info("[Astronomy Cloud] Capture persisted in the upload queue.");
                            }
                            else
                            {
                                Logger.Warning(
                                    "[Astronomy Cloud] Capture not queued because it is outside the server import capabilities.");
                            }
                        }
                        catch (Exception exception)
                        {
                            Logger.Error(
                                $"[Astronomy Cloud] Capture queue persistence failed ({exception.GetType().Name}).");
                            reportError("A completed capture could not be added to the Astronomy Cloud queue.");
                        }
                    });
                pending.Add(persistence);
            }
        }
        catch (Exception exception)
        {
            Logger.Error(
                $"[Astronomy Cloud] Capture metadata extraction failed ({exception.GetType().Name}).");
            reportError("A completed capture could not be added to the Astronomy Cloud queue.");
            return;
        }

        _ = persistence.ContinueWith(
            completed =>
            {
                _ = completed.Exception;
                lock (pendingGate)
                {
                    pending.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void Dispose()
    {
        Stop();
    }
}
