using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Files;
using Otomo.App.Shared.Platform;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>
/// The shared parts of NA-08 behind the platform services: the download for <c>fileId</c> shares, safe file names, the
/// MAUI Essentials defaults and the folder launcher (spec 21 §9.1, D42).
/// </summary>
public sealed class SharingAndFilesTests : IDisposable
{
    private static readonly NativeConnection Connection = new("https://otomo.example/base", "otd_secret", "p1");
    private readonly BridgeFakes.FakeServer _server = new();
    private readonly ServerFileDownloader _downloader;

    public SharingAndFilesTests() =>
        _downloader = new ServerFileDownloader(new HttpClient(_server), new BridgeFakes.TestPlatform(), NullLogger<ServerFileDownloader>.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _downloader.Dispose();
        _server.Dispose();
    }

    [Fact]
    public async Task A_download_lands_in_a_private_folder_under_the_servers_name()
    {
        var file = await _downloader.DownloadAsync(Connection, Guid.CreateVersion7(), Ct);

        Path.GetFileName(file.Path).ShouldBe("report.pdf");
        file.ContentType.ShouldBe("application/pdf");
        file.Length.ShouldBe(BridgeFakes.FakeServer.DownloadContent.Length);
        (await File.ReadAllTextAsync(file.Path, Ct)).ShouldBe(BridgeFakes.FakeServer.DownloadContent);
        var folder = Path.GetDirectoryName(file.Path)!;
        Path.GetFileName(folder).ShouldStartWith(ServerFileDownloader.FolderPrefix);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(file.Path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(folder).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task The_next_download_and_disposing_delete_earlier_files()
    {
        var first = await _downloader.DownloadAsync(Connection, Guid.CreateVersion7(), Ct);
        var second = await _downloader.DownloadAsync(Connection, Guid.CreateVersion7(), Ct);

        File.Exists(first.Path).ShouldBeFalse();
        Directory.Exists(Path.GetDirectoryName(first.Path)).ShouldBeFalse();
        File.Exists(second.Path).ShouldBeTrue();
        _downloader.Delete(second);
        Directory.Exists(Path.GetDirectoryName(second.Path)).ShouldBeFalse();
        var third = await _downloader.DownloadAsync(Connection, Guid.CreateVersion7(), Ct);
        _downloader.Dispose();
        Directory.Exists(Path.GetDirectoryName(third.Path)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("../../.bashrc", "bashrc")]
    [InlineData("..\\..\\evil.exe", "evil.exe")]
    [InlineData("a:b*c?.txt", "a_b_c_.txt")]
    [InlineData("line\nbreak.txt", "line_break.txt")]
    [InlineData("..", "file")]
    [InlineData("  ", "file")]
    [InlineData(null, "file")]
    [InlineData(" report.pdf. ", "report.pdf")]
    public void Server_file_names_lose_folders_and_forbidden_characters(string? name, string expected) => SafeFileNames.From(name).ShouldBe(expected);

    [Fact]
    public void Long_file_names_are_cut_keeping_the_extension()
    {
        var name = SafeFileNames.From(new string('ä', 300) + ".pdf");

        name.ShouldEndWith(".pdf");
        Encoding.UTF8.GetByteCount(name).ShouldBeLessThanOrEqualTo(SafeFileNames.MaxBytes);
    }

    [Fact]
    public async Task A_name_with_folders_from_the_server_stays_in_the_download_folder()
    {
        _server.Respond = _ => FileAnswer(new StringContent("x"), "../../escape.sh");

        var file = await _downloader.DownloadAsync(Connection, Guid.CreateVersion7(), Ct);

        Path.GetFileName(file.Path).ShouldBe("escape.sh");
        Path.GetDirectoryName(file.Path).ShouldStartWith(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar));
        Path.GetFileName(Path.GetDirectoryName(file.Path)).ShouldStartWith(ServerFileDownloader.FolderPrefix);
    }

    [Fact]
    public async Task A_refused_download_answers_download_failed_with_status_and_error_code_only()
    {
        _server.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"errorCode":"forbidden","detail":"secret text otd_secret"}""", Encoding.UTF8, "application/problem+json"),
        };

        var error = await Should.ThrowAsync<NativeBridgeException>(() => _downloader.DownloadAsync(Connection, Guid.CreateVersion7(), Ct));

        error.Code.ShouldBe(NativeBridgeErrorCodes.DownloadFailed);
        error.Message.ShouldBe("The server refused the download: forbidden (HTTP 403).");
    }

    [Fact]
    public async Task A_file_over_the_limit_is_not_downloaded()
    {
        _server.Respond = _ =>
        {
            var content = new StringContent("x");
            content.Headers.ContentLength = ServerFileDownloader.MaxBytes + 1;
            return FileAnswer(content, "big.bin");
        };

        var error = await Should.ThrowAsync<NativeBridgeException>(() => _downloader.DownloadAsync(Connection, Guid.CreateVersion7(), Ct));

        error.Code.ShouldBe(NativeBridgeErrorCodes.DownloadFailed);
        Directory.GetDirectories(Path.GetTempPath(), ServerFileDownloader.FolderPrefix + "*")
            .ShouldNotContain(d => Directory.GetFiles(d).Any(f => Path.GetFileName(f) == "big.bin"));
    }

    [Fact]
    public async Task An_unreachable_server_answers_download_failed()
    {
        _server.Respond = _ => throw new HttpRequestException(HttpRequestError.ConnectionError);

        (await Should.ThrowAsync<NativeBridgeException>(() => _downloader.DownloadAsync(Connection, Guid.CreateVersion7(), Ct)))
            .Code.ShouldBe(NativeBridgeErrorCodes.DownloadFailed);
    }

    [Fact]
    public void The_file_url_keeps_a_path_prefix_and_asks_for_a_download()
    {
        var id = Guid.Parse("01938a4e-0000-7000-8000-000000000001");
        ServerFileDownloader.FileUrl("https://otomo.example/base/", id).ToString()
            .ShouldBe("https://otomo.example/base/api/files/01938a4e-0000-7000-8000-000000000001?download=true");
    }

    [Theory]
    [InlineData("T", "text", "https://otomo.example/x", "https://otomo.example/x")]
    [InlineData("T", "text", null, "text")]
    [InlineData("T", null, null, "T")]
    public void Without_a_share_sheet_the_url_else_the_text_else_the_title_is_copied(string? title, string? text, string? url, string expected) =>
        new ShareContent(title, text, url is null ? null : new Uri(url), null).ClipboardText.ShouldBe(expected);

    [Fact]
    public async Task The_essentials_launcher_opens_the_url_and_answers_unsupported_when_nothing_can()
    {
        var launcher = new FakeLauncher();
        await new EssentialsExternalLauncher(launcher).OpenAsync(new Uri("https://example.com/"), Ct);
        launcher.Opened.ShouldBe([new Uri("https://example.com/")]);

        launcher.Result = false;
        (await Should.ThrowAsync<NativeBridgeException>(() => new EssentialsExternalLauncher(launcher).OpenAsync(new Uri("mailto:a@example.com"), Ct)))
            .Code.ShouldBe(NativeBridgeErrorCodes.Unsupported);
    }

    [Fact]
    public async Task The_essentials_share_sheet_shares_a_file_as_a_file_and_text_as_text()
    {
        var share = new FakeShare();
        var sheet = new EssentialsShareSheet(share);

        await sheet.ShareAsync(new ShareContent("T", "text", new Uri("https://otomo.example/x"), null), Ct);
        await sheet.ShareAsync(new ShareContent("Only a title", null, null, null), Ct);
        await sheet.ShareAsync(new ShareContent(null, null, null, new DownloadedFile("/tmp/otomo-share-x/report.pdf", "report.pdf", "application/pdf", 3)), Ct);

        share.Texts[0].Title.ShouldBe("T");
        share.Texts[0].Text.ShouldBe("text");
        share.Texts[0].Uri.ShouldBe("https://otomo.example/x");
        share.Texts[1].Text.ShouldBe("Only a title");
        share.Files.Single().Title.ShouldBe("report.pdf");
        share.Files.Single().File!.FullPath.ShouldBe("/tmp/otomo-share-x/report.pdf");
        share.Files.Single().File!.ContentType.ShouldBe("application/pdf");
    }

    [Fact]
    public async Task The_essentials_picker_picks_one_or_many_and_a_cancel_is_empty()
    {
        var picker = new FakePicker { Results = [new FileResult("/tmp/a.txt", "text/plain"), null, new FileResult("/tmp/b.png", "image/png")] };
        var native = new EssentialsFilePicker(picker, DevicePlatform.Android);

        (await native.PickAsync(new FilePickRequest(true, []), Ct)).Select(f => f.FileName).ShouldBe(["a.txt", "b.png"]);
        (await native.PickAsync(new FilePickRequest(false, []), Ct)).Select(f => f.FileName).ShouldBe(["a.txt"]);
        picker.Results = [];
        (await native.PickAsync(new FilePickRequest(true, []), Ct)).ShouldBeEmpty();
        picker.Results = null;
        (await native.PickAsync(new FilePickRequest(false, []), Ct)).ShouldBeEmpty();
    }

    [Fact]
    public void The_accept_list_becomes_a_filter_only_where_the_platform_can_express_it()
    {
        EssentialsFilePicker.FilterFor([], DevicePlatform.Android).ShouldBeNull();
        EssentialsFilePicker.FilterFor([".pdf", "image/*", ".PDF"], DevicePlatform.Android).ShouldBe(["application/pdf", "image/*"]);
        EssentialsFilePicker.FilterFor([".unknownext"], DevicePlatform.Android).ShouldBeNull();
        EssentialsFilePicker.FilterFor([".pdf", ".md"], DevicePlatform.WinUI).ShouldBe([".pdf", ".md"]);
        EssentialsFilePicker.FilterFor([".pdf", "image/*"], DevicePlatform.WinUI).ShouldBeNull();
        EssentialsFilePicker.FilterFor([".pdf"], DevicePlatform.iOS).ShouldBeNull();
    }

    [Fact]
    public void The_folder_launcher_passes_the_path_as_one_argument_without_a_shell()
    {
        var path = OperatingSystem.IsWindows() ? @"C:\Users\me\AppData\Local\otomo" : "/home/me/.local/share/otomo; rm -rf ~";

        var windows = ProcessFolderLauncher.StartInfo(path, OSPlatform.Windows);
        var mac = ProcessFolderLauncher.StartInfo(path, OSPlatform.OSX);

        windows.FileName.ShouldBe("explorer.exe");
        mac.FileName.ShouldBe("open");
        windows.ArgumentList.ShouldBe([path]);
        mac.ArgumentList.ShouldBe([path]);
        windows.UseShellExecute.ShouldBeFalse();
        Should.Throw<ArgumentException>(() => ProcessFolderLauncher.StartInfo("relative/folder", OSPlatform.OSX));
        Should.Throw<PlatformNotSupportedException>(() => ProcessFolderLauncher.StartInfo(path, OSPlatform.Linux));
    }

    private static HttpResponseMessage FileAnswer(HttpContent content, string name)
    {
        content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment") { FileName = name };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class FakeLauncher : ILauncher
    {
        public List<Uri> Opened { get; } = [];
        public bool Result { get; set; } = true;

        public Task<bool> CanOpenAsync(Uri uri) => Task.FromResult(Result);

        public Task<bool> OpenAsync(Uri uri)
        {
            Opened.Add(uri);
            return Task.FromResult(Result);
        }

        public Task<bool> OpenAsync(OpenFileRequest request) => Task.FromResult(Result);

        public Task<bool> TryOpenAsync(Uri uri) => OpenAsync(uri);
    }

    private sealed class FakeShare : IShare
    {
        public List<ShareTextRequest> Texts { get; } = [];
        public List<ShareFileRequest> Files { get; } = [];

        public Task RequestAsync(ShareTextRequest request)
        {
            Texts.Add(request);
            return Task.CompletedTask;
        }

        public Task RequestAsync(ShareFileRequest request)
        {
            Files.Add(request);
            return Task.CompletedTask;
        }

        public Task RequestAsync(ShareMultipleFilesRequest request) => throw new NotSupportedException();
    }

    private sealed class FakePicker : IFilePicker
    {
        public List<FileResult?>? Results { get; set; }

        public Task<FileResult?> PickAsync(PickOptions? options = null) => Task.FromResult(Results?.FirstOrDefault());

        public Task<IEnumerable<FileResult>?> PickMultipleAsync(PickOptions? options = null) =>
            Task.FromResult(Results?.OfType<FileResult>());
    }
}
