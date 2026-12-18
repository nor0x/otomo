namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>Whether the embedded server serves other devices now (glossary: sharing; spec 21 NA-11, D48).</summary>
public enum SharingState
{
    /// <summary>The server runs on loopback only, as the setting says.</summary>
    Off,

    /// <summary>The server listens on <c>0.0.0.0:&lt;port&gt;</c>.</summary>
    On,

    /// <summary>The setting is on, but the port was taken when the server started, so it runs on loopback only.</summary>
    PortInUse,

    /// <summary>No local server runs (starting, stopped, crashed, or another profile is active).</summary>
    Stopped,
}
