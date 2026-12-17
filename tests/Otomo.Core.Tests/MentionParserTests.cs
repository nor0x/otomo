using System.Text.Json;
using Otomo.Core.Entries;
using Otomo.Core.Mentions;
using Shouldly;

namespace Otomo.Core.Tests;

/// <summary>Spec 23 §6.4.2–4: parsing <c>@slug</c> mentions and addressing agents.</summary>
public sealed class MentionParserTests
{
    private static string[] Slugs(string text) => [.. MentionParser.Parse(text).Select(m => m.Slug)];

    [Theory]
    [InlineData("@ada hi", new[] { "ada" })]
    [InlineData("hi @ada", new[] { "ada" })]
    [InlineData("ask @ada, then @bob-2.", new[] { "ada", "bob-2" })]
    [InlineData("(@ada) [@bob] {@cy} \"@dee\" '@eve'", new[] { "ada", "bob", "cy", "dee", "eve" })]
    [InlineData("@ada's idea? @bob! @cy: @dee;", new[] { "ada", "bob", "cy", "dee" })]
    [InlineData("tab\t@ada\nnew line @bob", new[] { "ada", "bob" })]
    public void Finds_mentions_after_whitespace_brackets_and_quotes_before_punctuation(string text, string[] slugs) =>
        Slugs(text).ShouldBe(slugs);

    [Theory]
    [InlineData("mail me at me@ada.dev")]
    [InlineData("x@ada")]
    [InlineData(@"not a mention: \@ada")]
    [InlineData("@a is too short")]
    [InlineData("@ada_bot has an underscore")]
    [InlineData("@adaé is not ASCII")]
    [InlineData("@ is alone")]
    [InlineData("")]
    public void Ignores_emails_escapes_short_slugs_and_odd_endings(string text) => Slugs(text).ShouldBeEmpty();

    [Fact]
    public void Slugs_are_at_most_64_characters()
    {
        var longest = new string('a', 64);
        Slugs($"@{longest} hi").ShouldBe([longest]);
        Slugs($"@{longest}a hi").ShouldBeEmpty();
    }

    [Fact]
    public void Case_is_ignored_and_each_slug_counts_once_at_its_first_place()
    {
        var mentions = MentionParser.Parse("@Ada and @ADA and @bob and @ada");
        mentions.ShouldBe([new ParsedMention("ada", 0, 4), new ParsedMention("bob", 18, 4)]);
    }

    [Fact]
    public void Start_and_length_cover_the_at_sign_and_the_slug_in_utf16_units()
    {
        const string text = "😀 @Researcher look";
        var mention = MentionParser.Parse(text).Single();
        mention.ShouldBe(new ParsedMention("researcher", 3, 11));
        text.Substring(mention.Start, mention.Length).ShouldBe("@Researcher");
    }

    [Theory]
    [InlineData("use `@ada` here, but @bob", new[] { "bob" })]
    [InlineData("``code with ` and @ada`` then @bob", new[] { "bob" })]
    [InlineData("an unclosed ` backtick and @ada", new[] { "ada" })]
    [InlineData("```\n@ada\n```\n@bob", new[] { "bob" })]
    [InlineData("~~~python\nprint('@ada')\n~~~\n@bob", new[] { "bob" })]
    [InlineData("   ```\n@ada\n   ```\n@bob", new[] { "bob" })]
    [InlineData("````\n```\n@ada\n````\n@bob", new[] { "bob" })]
    [InlineData("@bob\n```\n@ada never closed", new[] { "bob" })]
    public void Code_spans_and_fenced_blocks_hold_no_mentions(string text, string[] slugs) => Slugs(text).ShouldBe(slugs);

    private static readonly Guid Host = Guid.CreateVersion7();
    private static readonly Guid Ada = Guid.CreateVersion7();
    private static readonly Guid Bob = Guid.CreateVersion7();

    private static Dictionary<string, MentionCandidate> Agents(params MentionCandidate[] agents) =>
        agents.ToDictionary(a => a.Slug, StringComparer.Ordinal);

    private static MentionCandidate Agent(Guid id, string slug, bool enabled = true, bool archived = false, HarnessKind harness = HarnessKind.Native) =>
        new(id, slug, enabled, archived, harness);

    private static MentionResolution Resolve(string text, Dictionary<string, MentionCandidate> agents, HarnessKind host = HarnessKind.Native, Func<Guid, bool>? busy = null) =>
        MentionAddressing.Resolve(MentionParser.Parse(text), agents, Host, host, busy ?? (_ => false));

    [Fact]
    public void Without_valid_mentions_the_host_is_addressed()
    {
        Resolve("hello", Agents()).ShouldBe(MentionResolution.None);
        var unknown = Resolve("hello @nobody", Agents());
        unknown.Mentions.ShouldBeEmpty();
        unknown.Guests.ShouldBeEmpty();
        unknown.AddressesHost.ShouldBeTrue();
        unknown.Ignored.ShouldBe([new IgnoredMention("nobody", MentionIgnoreReasons.NotFound)]);
    }

    [Fact]
    public void Guests_alone_do_not_address_the_host()
    {
        var resolution = Resolve("@ada what do you think?", Agents(Agent(Host, "helper"), Agent(Ada, "ada")));
        resolution.Guests.ShouldBe([Ada]);
        resolution.AddressesHost.ShouldBeFalse();
        resolution.Mentions.ShouldBe([new MentionRef(Ada, "ada", 0, 4)]);
    }

    [Fact]
    public void Mentioning_the_host_too_addresses_it_after_the_guests()
    {
        var resolution = Resolve("@ada and @bob, then @helper sums up", Agents(Agent(Host, "helper"), Agent(Ada, "ada"), Agent(Bob, "bob")));
        resolution.Guests.ShouldBe([Ada, Bob]);
        resolution.AddressesHost.ShouldBeTrue();
        resolution.Mentions.Select(m => m.AgentId).ShouldBe([Ada, Bob, Host]);
    }

    [Fact]
    public void Mentioning_only_the_host_is_an_ordinary_message()
    {
        var resolution = Resolve("@helper go", Agents(Agent(Host, "helper")));
        resolution.Guests.ShouldBeEmpty();
        resolution.AddressesHost.ShouldBeTrue();
        resolution.Mentions.ShouldBe([new MentionRef(Host, "helper", 0, 7)]);
    }

    [Fact]
    public void Archived_disabled_external_and_busy_agents_are_ignored_with_their_reason()
    {
        var c = Guid.CreateVersion7();
        var d = Guid.CreateVersion7();
        var resolution = Resolve("@ada @bob @cli @busy @ok", Agents(
            Agent(Ada, "ada", archived: true),
            Agent(Bob, "bob", enabled: false),
            Agent(c, "cli", harness: HarnessKind.ExternalCli),
            Agent(d, "busy"),
            Agent(Host, "ok")), busy: id => id == d);
        resolution.Ignored.ShouldBe([
            new IgnoredMention("ada", MentionIgnoreReasons.Archived),
            new IgnoredMention("bob", MentionIgnoreReasons.Disabled),
            new IgnoredMention("cli", MentionIgnoreReasons.ExternalCli),
            new IgnoredMention("busy", MentionIgnoreReasons.GuestBusy),
        ]);
        resolution.Guests.ShouldBeEmpty();
        resolution.AddressesHost.ShouldBeTrue();
    }

    [Fact]
    public void Threads_of_external_cli_agents_take_no_guests()
    {
        var resolution = Resolve("@ada and @helper", Agents(Agent(Ada, "ada"), Agent(Host, "helper")), host: HarnessKind.ExternalCli);
        resolution.Ignored.ShouldBe([new IgnoredMention("ada", MentionIgnoreReasons.ExternalCli)]);
        resolution.Guests.ShouldBeEmpty();
        resolution.Mentions.Select(m => m.AgentId).ShouldBe([Host]);
        resolution.AddressesHost.ShouldBeTrue();
    }

    [Fact]
    public void At_most_five_guests_per_message()
    {
        var agents = Enumerable.Range(1, 7).Select(i => Agent(Guid.CreateVersion7(), $"g{i}")).ToArray();
        var resolution = Resolve(string.Join(' ', agents.Select(a => "@" + a.Slug)), Agents(agents));
        resolution.Guests.ShouldBe(agents.Take(5).Select(a => a.AgentId));
        resolution.Ignored.ShouldBe([new IgnoredMention("g6", MentionIgnoreReasons.TooMany), new IgnoredMention("g7", MentionIgnoreReasons.TooMany)]);
    }

    [Fact]
    public void A_stored_message_without_mention_fields_addresses_the_host()
    {
        var old = JsonSerializer.Deserialize<UserMessagePayload>("""{"text":"hi","attachments":[],"submittedBy":"User"}""", OtomoJson.Options)!;
        old.Mentions.ShouldBeEmpty();
        old.AddressesHost.ShouldBeTrue();
    }
}
