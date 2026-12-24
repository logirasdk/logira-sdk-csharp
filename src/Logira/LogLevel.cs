namespace Logira;

/// <summary>The severity level of a log entry.</summary>
public enum LogLevel
{
    /// <summary>Informational message.</summary>
    Info,
    /// <summary>Warning — something unexpected but non-fatal.</summary>
    Warn,
    /// <summary>Error — an operation failed.</summary>
    Error,
    /// <summary>Debug — verbose diagnostic detail.</summary>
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
