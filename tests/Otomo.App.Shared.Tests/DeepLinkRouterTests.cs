using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary><see cref="DeepLinkRouter"/>: links reach the page once it has loaded, as routes (D42).</summary>
public sealed class DeepLinkRouterTests
{
    private readonly FakeWebHost _host = new();

    private DeepLinkRouter Router() => new(NullLogger<DeepLinkRouter>.Instance, _host);

    [Fact]
    public async Task A_link_while_the_page_is_loaded_goes_to_the_page_at_once()
    {
        var router = Router();
        _host.SetState(WebPageState.Loaded);

        router.Open("otomo://open?route=/inbox").ShouldBeTrue();

        (await _host.NextMessage()).ShouldBe(NativeHostScript.DeepLinkMessage("/inbox"));
        router.Pending.ShouldBeNull();
    }

    [Fact]
    public async Task A_link_before_the_page_has_loaded_waits_and_only_the_latest_is_kept()
    {
        var router = Router();
        _host.SetState(WebPageState.Loading);

        router.Open("otomo://open?route=/inbox").ShouldBeTrue();
        router.Open("otomo://open?route=/agents").ShouldBeTrue();

        router.Pending.ShouldBe("/agents");
        _host.Sent.ShouldBeEmpty();
        _host.SetState(WebPageState.Loaded);
        (await _host.NextMessage()).ShouldBe(NativeHostScript.DeepLinkMessage("/agents"));
        _host.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_pairing_link_opens_connect_with_the_link_rebuilt()
    {
        var router = Router();
        _host.SetState(WebPageState.Loaded);
        var link = "otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxl&code=K7QP-M3XD&evil=1";

        router.Open(link).ShouldBeTrue();

        (await _host.NextMessage()).ShouldBe(NativeHostScript.DeepLinkMessage(
            "/connect?pair=" + Uri.EscapeDataString("otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxl&code=K7QP-M3XD")));
    }

    [Theory]
    [InlineData("otomo://open?route=//evil.example")]
    [InlineData("https://evil.example/")]
    [InlineData(null)]
    public void Refused_links_send_nothing_and_keep_the_waiting_one(string? link)
    {
        var router = Router();
        router.Open("otomo://open?route=/inbox");

        router.Open(link).ShouldBeFalse();

        router.Pending.ShouldBe("/inbox");
        _host.Sent.ShouldBeEmpty();
    }

    [Fact]
    public void Without_a_web_host_links_are_dropped()
    {
        new DeepLinkRouter(NullLogger<DeepLinkRouter>.Instance).Open("otomo://open?route=/inbox").ShouldBeFalse();
    }

    private sealed class FakeWebHost : IOtomoWebHost
    {
        private readonly System.Threading.Channels.Channel<string> _messages = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public List<string> Sent { get; } = [];
        public View View => throw new NotSupportedException();
        public WebPageState PageState { get; private set; }

        public event EventHandler<WebPageState>? PageStateChanged;

        public event EventHandler<string>? MessageFromJs
        {
            add { }
            remove { }
        }

        public void SetState(WebPageState state)
        {
            PageState = state;
            PageStateChanged?.Invoke(this, state);
        }

        public async Task<string> NextMessage() =>
            await _messages.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        public Task LoadAsync(WebHostSource source, CancellationToken ct) => Task.CompletedTask;

        public Task SendToJsAsync(string json, CancellationToken ct)
        {
            lock (Sent)
            {
                Sent.Add(json);
            }
            _messages.Writer.TryWrite(json);
            return Task.CompletedTask;
        }
    }
}
