using Rhinoscape.Protocol;

namespace Rhinoscape.Sim;

/// <summary>
/// Console log of every message. Unless verbose, long runs of the same message type in one
/// direction (e.g. 2000 InstanceUpserts in a snapshot) are collapsed after the first few.
/// </summary>
internal sealed class MessageLog
{
    private const int RunHead = 3;
    private readonly bool _verbose;
    private readonly object _lock = new();
    private MessageType? _runType;
    private bool _runOutgoing;
    private int _runCount;

    public MessageLog(bool verbose) { _verbose = verbose; }

    public void Info(string text)
    {
        lock (_lock)
        {
            FlushRun();
            Console.WriteLine($"{Stamp()}   {text}");
        }
    }

    public void Message(Message m, bool outgoing)
    {
        lock (_lock)
        {
            if (!_verbose && _runType == m.Type && _runOutgoing == outgoing)
            {
                _runCount++;
                if (_runCount > RunHead) return;
            }
            else
            {
                FlushRun();
                _runType = m.Type; _runOutgoing = outgoing; _runCount = 1;
            }
            Console.WriteLine($"{Stamp()} {(outgoing ? "->" : "<-")} {m}");
        }
    }

    private void FlushRun()
    {
        if (_runCount > RunHead)
            Console.WriteLine($"{Stamp()} {(_runOutgoing ? "->" : "<-")} ... {_runCount - RunHead} more {_runType}");
        _runType = null; _runCount = 0;
    }

    private static string Stamp() => DateTime.Now.ToString("HH:mm:ss.fff");
}
