using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.Core;
using Otomo.Persistence.Files;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Persistence.Tests;

public sealed class BlobStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("otomo-blobs-").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static MemoryStream Content(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task Same_content_is_stored_once()
    {
        var store = new LocalDiskBlobStore(_root);
        var first = await store.PutAsync(Content("hello"), Ct);
        var second = await store.PutAsync(Content("hello"), Ct);

        second.ShouldBe(first);
        first.SizeBytes.ShouldBe(5);
        first.Sha256.ShouldBe("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824");
        Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Where(f => !f.Contains(".tmp", StringComparison.Ordinal)).Count().ShouldBe(1);

        await using var read = await store.OpenReadAsync(first.Sha256, Ct);
        (await new StreamReader(read).ReadToEndAsync(Ct)).ShouldBe("hello");
    }

    [Fact]
    public async Task Concurrent_puts_of_the_same_content_are_safe()
    {
        var store = new LocalDiskBlobStore(_root);
        var payload = new string('x', 200_000);
        var refs = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => store.PutAsync(Content(payload), Ct), Ct)));

        refs.Select(r => r.Sha256).Distinct().Count().ShouldBe(1);
        (await store.ExistsAsync(refs[0].Sha256, Ct)).ShouldBeTrue();
        Directory.GetFiles(Path.Combine(_root, ".tmp")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Missing_blob_and_invalid_hash_are_errors()
    {
        var store = new LocalDiskBlobStore(_root);
        var missing = await Should.ThrowAsync<OtomoException>(() => store.OpenReadAsync(new string('a', 64), Ct));
        missing.ErrorCode.ShouldBe("blob_not_found");
        var invalid = await Should.ThrowAsync<OtomoException>(() => store.OpenReadAsync("../../etc/passwd", Ct));
        invalid.ErrorCode.ShouldBe("invalid_blob_hash");
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Garbage_collection_removes_only_unreferenced_blobs_older_than_a_day(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        var store = new LocalDiskBlobStore(_root);

        await using var db = database.CreateContext();
        var files = new FileService(db, store);
        var kept = await files.CreateAsync(Content("referenced"), "a.txt", "text/plain", FileOrigin.ChatUpload, Ct);
        var orphanOld = await store.PutAsync(Content("orphan old"), Ct);
        var orphanNew = await store.PutAsync(Content("orphan new"), Ct);

        // The fake clock starts in 2026-01-01; blobs written "now" by the OS are far in the future of it.
        var clock = TestClock.Create(DateTimeOffset.UtcNow);
        File.SetLastWriteTimeUtc(Path.Combine(_root, orphanOld.Sha256[..2], orphanOld.Sha256), DateTime.UtcNow.AddHours(-25));
        File.SetLastWriteTimeUtc(Path.Combine(_root, kept.BlobHash[..2], kept.BlobHash), DateTime.UtcNow.AddHours(-48));

        var gc = new BlobGarbageCollector(db, store, clock, NullLogger<BlobGarbageCollector>.Instance);
        (await gc.CollectAsync(Ct)).ShouldBe(1);

        (await store.ExistsAsync(orphanOld.Sha256, Ct)).ShouldBeFalse();
        (await store.ExistsAsync(orphanNew.Sha256, Ct)).ShouldBeTrue();
        (await store.ExistsAsync(kept.BlobHash, Ct)).ShouldBeTrue();
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\me\\notes.txt", "notes.txt")]
    [InlineData("..", "file")]
    [InlineData("a\u0000b.txt", "ab.txt")]
    public void File_names_are_sanitized(string input, string expected) =>
        FileService.SanitizeFileName(input).ShouldBe(expected);
}
