# Profiles

`ActiveConnection`: the server the app talks to now, which `getConnection` returns and the web host's CSP and
navigation rule admit (NA-03; set by NA-05 and NA-07). `IServerProfiles`: the saved server profiles behind the
bridge's profile methods (NA-04); `ServerProfilesStub` is an empty store until NA-07 builds `ServerProfileStore` over
the platform's preferences and secure storage (spec 21 §4, §6.3).
