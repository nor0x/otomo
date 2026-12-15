namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>The embedded server's state (spec 21 §5.4).</summary>
public enum EmbeddedServerState
{
    /// <summary>Not started yet, or stopped on purpose (quit).</summary>
    Stopped,

    /// <summary>Launched (or relaunched after a crash) and waiting for <c>/health/ready</c>.</summary>
    Starting,

    /// <summary>Ready; the active connection points at it.</summary>
    Running,

    /// <summary>Gave up: the app shows the error screen (<see cref="EmbeddedServerFailure"/> says why).</summary>
    Crashed,
}

/// <summary>Why the embedded server is <see cref="EmbeddedServerState.Crashed"/>.</summary>
public enum EmbeddedServerFailure
{
    None,

    /// <summary>No <c>otomo-server</c> executable in the app (spec 21 §5.4, NA-06).</summary>
    NotFound,

    /// <summary>The process could not be started, or the token file could not be written.</summary>
    StartFailed,

    /// <summary><c>/health/ready</c> did not answer within 60 s; the process was killed.</summary>
    NotReady,

    /// <summary>It exited after it had been restarted 3 times within 5 minutes.</summary>
    CrashedTooOften,
}
