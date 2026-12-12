// rhinoscape-sim: plays the Rhino plugin's role (pipe server) with a synthetic scene so the app
// can be developed without Rhino.
//
//   dotnet run --project tools/sim -- --pipe rhinoscape-sim [--inject-gap] [--rate 2] [--verbose]
//
// --pipe <name>   pipe name (default rhinoscape-sim); the app connects with --pipe <name>
// --rate <s>      seconds between deltas (default 2)
// --inject-gap    skip one revision once (on the 3rd delta) to exercise snapshot recovery
// --verbose       log every message (default collapses long runs, e.g. 2000 InstanceUpserts)

using Rhinoscape.Protocol;
using Rhinoscape.Sim;

string pipe = "rhinoscape-sim";
double rate = 2;
bool injectGap = false, verbose = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--pipe" when i + 1 < args.Length: pipe = args[++i]; break;
        case "--rate" when i + 1 < args.Length: rate = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--inject-gap": injectGap = true; break;
        case "--verbose": verbose = true; break;
        case "-h" or "--help":
            Console.WriteLine("usage: rhinoscape-sim [--pipe rhinoscape-sim] [--rate 2] [--inject-gap] [--verbose]");
            return 0;
        default:
            Console.Error.WriteLine($"unknown argument '{args[i]}' (try --help)");
            return 2;
    }
}
if (rate <= 0) rate = 2;

var log = new MessageLog(verbose);
var scene = new SyntheticScene();
var server = new SceneServer(pipe, scene.WriteSnapshot, new SceneServerOptions
{
    DocumentId = new Guid("5c3a1f0e-1d2b-4c5d-9e8f-0a1b2c3d4e5f"),
    DocumentName = "rhinoscape-sim.3dm",
    RhinoVersion = "sim",
    UnitScaleToMetres = 1.0,
    Log = log.Info,
    Trace = log.Message,
});
server.Start();
log.Info($"simulated plugin listening on \\\\.\\pipe\\{server.PipeName}; start the app with --pipe {server.PipeName}. Ctrl+C to quit.");

using var quit = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Cancel(); };

int tick = 0;
bool gapInjected = false;
while (!quit.IsCancellationRequested)
{
    try { await Task.Delay(TimeSpan.FromSeconds(rate), quit.Token); }
    catch (OperationCanceledException) { break; }

    var sender = server.Sender;
    tick++;
    if (sender is null)
    {
        scene.Step(tick, null); // keep the document moving; the next session's snapshot carries it
        continue;
    }
    if (injectGap && !gapInjected && sender.DeltasSent >= 2)
    {
        sender.InjectRevisionGap();
        gapInjected = true;
        log.Info($"--inject-gap: skipped revision r{sender.Revision}; the app should request a snapshot");
    }
    using var batch = sender.BeginDelta();
    string what = scene.Step(tick, batch);
    batch.Commit();
    log.Info($"delta: {what} (unacked {sender.UnacknowledgedCount}, maps alive {sender.LiveMeshMapCount})");
}

log.Info("shutting down");
await server.StopAsync("simulator exiting");
return 0;
