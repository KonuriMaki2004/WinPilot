using System.Collections.Concurrent;

namespace WinPilot.Core.Native;

/// <summary>
/// Persistent STA worker thread for WPF RenderTargetBitmap, Clipboard, and UIA COM calls.
/// Eliminates per-call OS thread creation and WPF/DirectWrite thread initialization overhead.
/// </summary>
public static class StaRunner
{
    private static readonly BlockingCollection<Action> Queue = new();
    private static readonly Thread WorkerThread;

    static StaRunner()
    {
        WorkerThread = new Thread(PumpLoop)
        {
            IsBackground = true,
            Name = "WinPilot.StaWorker"
        };
        WorkerThread.SetApartmentState(ApartmentState.STA);
        WorkerThread.Start();
    }

    private static void PumpLoop()
    {
        foreach (var work in Queue.GetConsumingEnumerable())
        {
            try { work(); }
            catch { }
        }
    }

    public static T Run<T>(Func<T> func)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return func();
        }

        T? result = default;
        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);

        Queue.Add(() =>
        {
            try
            {
                result = func();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                done.Set();
            }
        });

        done.Wait();
        if (captured != null) throw new AggregateException("STA operation failed.", captured);
        return result!;
    }

    public static void Run(Action action)
    {
        Run(() =>
        {
            action();
            return true;
        });
    }
}
