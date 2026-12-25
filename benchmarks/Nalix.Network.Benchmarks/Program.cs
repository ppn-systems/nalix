using BenchmarkDotNet.Running;

namespace Nalix.Network.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--probe")
        {
            Connections.TcpLifecycleAllocationProbe.Run();
            return;
        }

        if (args.Length is >= 1 and <= 3 && args[0] == "--receive-lifecycle")
        {
            int threads = args.Length >= 2 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 1;
            Connections.ReceiveLifecycleProbe.Run(threads, args.Length == 3 && args[2] == "dispose");
            return;
        }

        if (args.Length is 1 or 2 && args[0] == "--send")
        {
            int threads = args.Length == 2 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 1;
            Connections.SendProbe.Run(threads);
            return;
        }

        if (args.Length is 1 or 2 && args[0] == "--websocket-receive")
        {
            int milliseconds = args.Length == 2 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 1000;
            Connections.WebSocketReceiveProbe.RunAsync(milliseconds).GetAwaiter().GetResult();
            return;
        }

        if (args.Length == 1 && args[0] == "--send-lock")
        {
            Connections.SendLockProbe.Run();
            return;
        }

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
