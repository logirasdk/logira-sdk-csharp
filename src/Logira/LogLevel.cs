namespace Logira;

public enum LogLevel
{
    Info,
    Warn,
    Error,
    Debug
}

internal static class LogLevelExtensions
{
    internal static string ToValue(this LogLevel level) => level switch
    {
        LogLevel.Info  => "info",
        LogLevel.Warn  => "warn",
        LogLevel.Error => "error",
        LogLevel.Debug => "debug",
        _              => throw new ArgumentOutOfRangeException(nameof(level))
    };
}
