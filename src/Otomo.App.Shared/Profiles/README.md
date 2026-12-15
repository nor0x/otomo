# Profiles

`ActiveConnection`: the server the app talks to now, which `getConnection` returns and the web host's CSP and
navigation rule admit (NA-03; set by the embedded server manager for `local`, NA-05, and by the profile store for a
remote profile, NA-07). `IServerProfiles`: the saved server profiles behind the bridge's profile methods (NA-04).

`ServerProfileStore` (NA-07, D41) implements it over the platform's preferences (`ILocalPreferences`) and secure
storage (`ISecureTokenStore`), both in `Platform/`: the profiles and the last active one in the preference
`otomo.profiles`, each device token under `otomo.profile.<id>.token`. `PairingUrlRule` is the URL rule of spec 21 §6.3
(https; http to loopback; http to a private address only after the user confirmed), `ServerPairingClient` the calls to
the server (`POST /api/devices/pair`, `DELETE /api/devices/{id}`). `ILocalServerControl` is what the store needs of the
embedded server (`EmbeddedServerManager`): it releases it when a remote profile becomes active. `MainPage` starts with
the profile `ActivateStartupProfileAsync` chooses and loads the SPA again on `ActiveProfileChanged`.
