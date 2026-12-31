namespace Wait.Cli.Transport;

/// <summary>Diagnostic trace surface consumed by <see cref="JsonRpcPeer"/> (never stdout in production).</summary>
public interface ITraceSink
{
    bool IsEnabled { get; }

    void Log(string direction, string message);
}
