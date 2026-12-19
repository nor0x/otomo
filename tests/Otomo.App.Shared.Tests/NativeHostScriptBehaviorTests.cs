using System.Diagnostics;
using System.Text.Json;
using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>Runs the injected script in Node with a stand-in window, so <c>invoke</c> and <c>onDeepLink</c> are checked as JavaScript.</summary>
public sealed class NativeHostScriptBehaviorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("otomo-hostscript-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string Harness = """
        const vm = require('node:vm');
        const fs = require('node:fs');
        const script = fs.readFileSync(process.argv[2], 'utf8');
        const tick = () => new Promise((resolve) => setTimeout(resolve, 5));
        function load(origin, topFrame, reply, pathname = '/') {
          const g = { location: { origin, pathname }, console, setTimeout, sent: [] };
          g.window = g;
          g.top = topFrame ? g : {};
          g.__transport = (request) => { g.sent.push(request); return Promise.resolve(reply(JSON.parse(request))); };
          vm.createContext(g);
          vm.runInContext(script, g);
          return g;
        }
        (async () => {
          const out = {};
          const g = load('app://0.0.0.1', true, (r) => r.method === 'fail'
            ? JSON.stringify({ error: { code: 'invalid_argument', message: 'nope' } })
            : JSON.stringify({ result: { echo: r } }));
          const native = g.__OTOMO_NATIVE__;
          out.shape = { platform: native.platform, version: native.version, invoke: typeof native.invoke, onDeepLink: typeof native.onDeepLink, onResume: typeof native.onResume, frozen: Object.isFrozen(native) };
          out.result = await native.invoke('getConnection');
          out.withArgs = await native.invoke('openExternal', { url: 'https://example.com' });
          try { await native.invoke('fail', {}); } catch (e) { out.error = { name: e.name, code: e.code, message: e.message }; }
          g.__OTOMO_NATIVE__ = 'replaced';
          out.replaced = g.__OTOMO_NATIVE__ !== native;
          g.__otomoNativeReceive('{"type":"deepLink","route":"/inbox"}');
          g.__otomoNativeReceive('{"type":"deepLink","route":"//evil.example"}');
          g.__otomoNativeReceive('{"type":"deepLink","route":"javascript:alert(1)"}');
          g.__otomoNativeReceive(JSON.stringify({ type: 'deepLink', route: '/\\evil.example' }));
          g.__otomoNativeReceive(JSON.stringify({ type: 'deepLink', route: '/inbox x' }));
          g.__otomoNativeReceive(JSON.stringify({ type: 'deepLink', route: '/inbox\nx' }));
          g.__otomoNativeReceive(JSON.stringify({ type: 'deepLink', route: '/' + 'a'.repeat(2048) }));
          g.__otomoNativeReceive('not json');
          const routes = [];
          const off = native.onDeepLink((route) => routes.push(route));
          await tick();
          g.__otomoNativeReceive('{"type":"deepLink","route":"/agents/1"}');
          off();
          g.__otomoNativeReceive('{"type":"deepLink","route":"/after-unsubscribe"}');
          await tick();
          out.routes = routes;
          const resumes = [];
          const offResume = native.onResume((info) => resumes.push(info));
          g.__otomoNativeReceive('{"type":"resumed","backgroundMs":600000}');
          g.__otomoNativeReceive('{"type":"resumed","backgroundMs":-1}');
          g.__otomoNativeReceive('{"type":"resumed","backgroundMs":1.5}');
          g.__otomoNativeReceive('{"type":"resumed","backgroundMs":"5"}');
          g.__otomoNativeReceive('{"type":"resumed","backgroundMs":2592000001}');
          g.__otomoNativeReceive('{"type":"resumed"}');
          offResume();
          g.__otomoNativeReceive('{"type":"resumed","backgroundMs":1}');
          out.resumes = resumes;
          try { native.onResume('x'); } catch (e) { out.resumeTypeError = e.name; }
          out.otherOrigin = typeof load('https://evil.example', true, () => '{}').__OTOMO_NATIVE__;
          // What the script put on window (the harness's own sent requests carry the key, of course).
          out.keyOnWindow = Object.getOwnPropertyNames(g).filter((n) => n !== 'sent')
            .some((n) => { try { return JSON.stringify(g[n]).includes('k3y') || String(g[n]).includes('k3y'); } catch { return String(g[n]).includes('k3y'); } });
          out.subframe = typeof load('app://0.0.0.1', false, () => '{}').__OTOMO_NATIVE__;
          out.server = typeof load('http://127.0.0.1:5391', true, () => '{}').__OTOMO_NATIVE__;
          out.otherPort = typeof load('http://127.0.0.1:5392', true, () => '{}').__OTOMO_NATIVE__;
          out.frameRoute = typeof load('app://0.0.0.1', true, () => '{}', '/_frame/api/home/blocks/x/1/radar/frame').__OTOMO_NATIVE__;
          console.log(JSON.stringify(out));
        })().catch((e) => { console.error(e); process.exit(1); });
        """;

    [Fact]
    public async Task Invoke_and_deep_links_behave_as_maui_bridge_expects()
    {
        var node = FindNode();
        Assert.SkipWhen(node is null, "Node.js is not installed.");
        var scriptPath = Path.Combine(_dir, "host.js");
        var harnessPath = Path.Combine(_dir, "harness.js");
        await File.WriteAllTextAsync(scriptPath, NativeHostScript.Build("linux", "0.1.0", ["app://0.0.0.1", "http://127.0.0.1:5391"],
            "(request) => window.__transport(request)", "k3y"), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(harnessPath, Harness, TestContext.Current.CancellationToken);

        using var process = Process.Start(new ProcessStartInfo(node!, [harnessPath, scriptPath])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _dir,
        })!;
        var stdout = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        process.ExitCode.ShouldBe(0, stderr);

        var r = JsonElement.Parse(stdout);
        r.GetProperty("shape").GetRawText().ShouldBe("""{"platform":"linux","version":"0.1.0","invoke":"function","onDeepLink":"function","onResume":"function","frozen":true}""");
        r.GetProperty("result").GetRawText().ShouldBe("""{"echo":{"key":"k3y","method":"getConnection","args":null}}""");
        r.GetProperty("withArgs").GetRawText().ShouldBe("""{"echo":{"key":"k3y","method":"openExternal","args":{"url":"https://example.com"}}}""");
        r.GetProperty("error").GetRawText().ShouldBe("""{"name":"NativeBridgeError","code":"invalid_argument","message":"nope"}""");
        r.GetProperty("replaced").GetBoolean().ShouldBeFalse();
        r.GetProperty("keyOnWindow").GetBoolean().ShouldBeFalse();
        r.GetProperty("routes").GetRawText().ShouldBe("""["/inbox","/agents/1"]""");
        r.GetProperty("resumes").GetRawText().ShouldBe("""[{"backgroundMs":600000}]""");
        r.GetProperty("resumeTypeError").GetString().ShouldBe("TypeError");
        r.GetProperty("otherOrigin").GetString().ShouldBe("undefined");
        r.GetProperty("subframe").GetString().ShouldBe("undefined");
        r.GetProperty("server").GetString().ShouldBe("object");
        r.GetProperty("otherPort").GetString().ShouldBe("undefined");
        r.GetProperty("frameRoute").GetString().ShouldBe("undefined");
    }

    private static string? FindNode() => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(dir => Path.Combine(dir, OperatingSystem.IsWindows() ? "node.exe" : "node"))
        .FirstOrDefault(File.Exists);
}
