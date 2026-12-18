namespace PcRemote;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--test-ports")
        {
            string? pin = args.Length >= 4 ? args[3] : null;
            using var srv = new RemoteServer(int.Parse(args[1]), int.Parse(args[2]), pin, testMode: true);
            srv.Start();
            Thread.Sleep(Timeout.Infinite);
            return;
        }

        using var mutex = new Mutex(true, @"Local\PcRemoteTrayApp", out bool createdNew);
        if (!createdNew) return;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
    }
}
