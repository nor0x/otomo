# EmbeddedServer

`EmbeddedServerManager` starts and supervises the bundled `otomo-server` on desktop (D2, spec 21 §5.4, NA-05):
start with a per-run port and `ote_` token (`embedded.token`, 0600), health wait, crash restarts, quit, and the
keep-running mode (`desktop.json`, `embedded.json`). What it needs from the platform is behind interfaces with shared
implementations: `IServerProcessLauncher` (`ProcessServerLauncher`, `EmbeddedServerLocator`), `IEmbeddedServerClient`,
`IEmbeddedServerFiles`, `ILoopbackPorts` and `TimeProvider`; the head gives the app-data folder (`IAppDataFolder`) and
calls `QuitAsync` when the app quits. `EmbeddedServerScreens.cs` holds the splash and the error screen (spec 21 §7).
