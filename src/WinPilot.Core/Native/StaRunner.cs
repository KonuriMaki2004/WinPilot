namespace WinPilot.Core.Native;

public static class StaRunner
{
    public static T Run<T>(Func<T> func)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return func();
        }

        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = func();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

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
