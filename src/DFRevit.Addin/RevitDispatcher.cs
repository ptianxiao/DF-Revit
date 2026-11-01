using System.Collections.Concurrent;
using Autodesk.Revit.UI;
using DFRevit.Bridge;

namespace DFRevit.Addin;

/// <summary>Moves work from the server's threads onto Revit's, the only one allowed to touch the API.</summary>
public sealed class RevitDispatcher : IExternalEventHandler
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ConcurrentQueue<Action<UIApplication>> _queue = new();
    private readonly ExternalEvent _event;

    /// <summary>Call from OnStartup: an ExternalEvent can only be created in a Revit API context.</summary>
    public RevitDispatcher(UIControlledApplication app)
    {
        _event = ExternalEvent.Create(this);
        // Revit can otherwise sit on a raised event until the user next moves the mouse over it.
        app.Idling += (_, e) => { if (!_queue.IsEmpty) e.SetRaiseWithoutDelay(); };
    }

    public async Task<T> Run<T>(Func<UIApplication, T> work, CancellationToken ct)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Enqueue(app =>
        {
            // A caller that gave up has been told it failed, so its work must not happen afterwards.
            if (done.Task.IsCompleted) return;
            try { done.TrySetResult(work(app)); }
            catch (Exception e) { done.TrySetException(e); }
        });
        _event.Raise();
        try
        {
            return await done.Task.WaitAsync(Timeout, ct);
        }
        catch (TimeoutException)
        {
            done.TrySetCanceled();
            throw new ToolException($"Revit did not respond within {Timeout.TotalSeconds:0} seconds. It may be showing a dialog or be in the middle of a command; finish that and try again.");
        }
    }

    public void Execute(UIApplication app)
    {
        while (_queue.TryDequeue(out var job)) job(app);
    }

    public string GetName() => "DF Revit Bridge";
}
