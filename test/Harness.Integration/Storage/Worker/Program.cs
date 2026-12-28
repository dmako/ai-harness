using Harness.Core.Providers;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Storage;

switch (args[0])
{
    case "idle":
        // reads nothing and writes nothing until it is killed
        Thread.Sleep(Timeout.Infinite);
        return;
    case "idle-providers":
        Console.WriteLine(PoolRunsBesideIdleProviders() ? "free" : "blocked");
        return;
}

using var database = HarnessDatabase.Open(args[1]);
switch (args[0])
{
    case "put":
        database.PutDiagnostic(args[2], args[3]);
        break;
    case "hold":
        database.WithTransaction(
            (connection, transaction) =>
            {
                Console.WriteLine("LOCKED");
                Console.Out.Flush();
                Console.ReadLine();
                return 0;
            }
        );
        break;
    default:
        throw new ArgumentException("Unknown worker operation.");
}

Console.WriteLine(database.SchemaVersion());

// More providers than pool threads, each with a read pending on both outputs and a write its full pipe holds back.
// The pool may not grow past its first threads, so one held by such an operation stays held, on any machine.
static bool PoolRunsBesideIdleProviders()
{
    var threads = Environment.ProcessorCount;
    ThreadPool.GetMaxThreads(out _, out var completion);
    if (!ThreadPool.SetMaxThreads(threads, completion))
    {
        throw new InvalidOperationException("The pool's size cannot be limited.");
    }

    var factory = new ProviderProcessFactory();
    var worker = Path.Combine(AppContext.BaseDirectory, "Harness.StorageWorker.dll");
    var options = new ProviderProcessOptions("dotnet", [worker, "idle"]);
    List<IProviderProcess> providers = [];
    try
    {
        List<Task> pending = [];
        for (var i = 0; i <= threads; i++)
        {
            var provider = factory.Start(options);
            providers.Add(provider);
            pending.Add(provider.Output.ReadAsync(new byte[1]).AsTask());
            pending.Add(provider.Error.ReadAsync(new byte[1]).AsTask());
            pending.Add(provider.Input.WriteAsync(new byte[1024 * 1024]).AsTask());
        }

        var other = Task.Run(() => pending.TrueForAll(operation => !operation.IsCompleted));
        // Only a hang takes this long.
        return other.Wait(TimeSpan.FromSeconds(15)) && other.Result;
    }
    finally
    {
        providers.ForEach(provider => provider.KillTree());
    }
}
