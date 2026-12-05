using System.Windows.Threading;

namespace RatioSimulator.Tests;

internal static class Program
{
    [STAThread]
    public static int Main()
    {
        int passed = 0, failed = 0;
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        void Check(string name, bool result)
        {
            if (result) { passed++; Console.WriteLine($"PASS {name}"); }
            else { failed++; Console.Error.WriteLine($"FAIL {name}"); }
        }
        dispatcher.InvokeAsync(async () =>
        {
            try
            {
                ParserRegressionTests.Run(Check);
                await EngineRegressionTests.Run(Check);
                await NetworkRegressionTests.Run(Check);
                await UiRegressionTests.Run(Check);
            }
            catch (Exception ex) { failed++; Console.Error.WriteLine(ex); }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
        });
        Dispatcher.Run();
        Console.WriteLine($"{passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }
}
