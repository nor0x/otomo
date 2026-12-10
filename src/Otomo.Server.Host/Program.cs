using Otomo.Server;

var builder = OtomoServer.CreateBuilder(args);
var app = OtomoServer.Build(builder);
await app.RunAsync();
