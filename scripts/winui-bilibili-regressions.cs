// This deterministic HTTP fixture is compiled only into instrumented QA builds.
// No network, real account or existing library data is used in these cases.
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Services.Vod.Native;
using TV.Views;

namespace TV;

internal sealed class WindowBilibiliFixture : HttpMessageHandler
{
    internal static bool IsEnabled => Environment.GetEnvironmentVariable("TV_QA_SITE") == "DesktopLayout" &&
        Environment.GetEnvironmentVariable("TV_DATA_ROOT") is { Length: > 0 } root &&
        File.Exists(Path.Combine(root, "winui-qa.fixture"));
    internal static TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _session = Guid.NewGuid().ToString("N");
    private int _poll;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (!IsEnabled || request.Method != HttpMethod.Get || request.RequestUri is not { Scheme: "https" } url)
            throw new InvalidOperationException("unexpected account transport");
        var passport = url.IdnHost == "passport.bilibili.com";
        if (!passport && url.IdnHost != "api.bilibili.com") throw new InvalidOperationException("unexpected account host");
        var cookie = request.Headers.TryGetValues("Cookie", out var values) ? string.Join("", values) : "";
        if (cookie != (passport ? "" : "SESSDATA=" + _session)) throw new InvalidOperationException("wrong fixture session");
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        var save = false;
        object data;
        switch (url.AbsolutePath)
        {
            case "/x/passport-login/web/qrcode/generate" when passport:
                data = new { qrcode_key = "fixture", url = "https://account.bilibili.com/fixture" };
                break;
            case "/x/passport-login/web/qrcode/poll" when passport && query["qrcode_key"] == "fixture":
                var status = Interlocked.Increment(ref _poll) switch { 1 => 86101, 2 => 86090, _ => 0 };
                data = new { code = status };
                save = status == 0;
                break;
            case "/x/web-interface/nav":
                data = new { isLogin = true, mid = 7, uname = "离线测试" };
                break;
            case "/x/v3/fav/folder/created/list-all" when query["up_mid"] == "7":
                data = new { list = new[]
                {
                    new { id = 12, title = "影像收藏", media_count = 3 },
                    new { id = 18, title = "一座城市的声音与色彩 · 试验收藏夹", media_count = 1 }
                } };
                break;
            case "/x/v3/fav/resource/list" when query["order"] == "pubtime" && query["ps"] == "20":
                var second = query["media_id"] == "18";
                if (query["media_id"] is not ("12" or "18")) throw new InvalidOperationException("wrong folder");
                if (query["keyword"] == "过期请求")
                {
                    Waiting.TrySetResult();
                    // Deliberately complete a late response after cancellation.
                    await Resume.Task.WaitAsync(TimeSpan.FromSeconds(7), CancellationToken.None);
                    data = new { medias = new[] { Video(110, "过期结果") }, has_more = false };
                }
                else if (second)
                    data = new { medias = new[] { Video(102, "城市漫游") }, has_more = false };
                else if (query["pn"] == "1")
                    data = new { medias = new[] { Video(100, "森林的四季"), Video(120, "已失效视频") }, has_more = true };
                else
                    data = new { medias = new[] { Video(100, "森林的四季"), Video(101, "向海而行") }, has_more = false };
                break;
            case "/x/space/bangumi/follow/list" when query["vmid"] == "7" && query["ps"] == "30":
                var series = query["type"] == "2";
                if (query["follow_status"] != "3") throw new InvalidOperationException("wrong status");
                data = new
                {
                    list = Enumerable.Range(0, 9).Select(i => new
                    {
                        season_id = (series ? 400 : 300) + i,
                        title = (series ? "剧集" : "番剧") + "测试 " + (i + 1), follow_status = 3,
                        season_type_name = series ? "电视剧" : "番剧", new_ep = new { index_show = "全 12 集" }
                    }).ToArray(),
                    total = 9
                };
                break;
            default: throw new InvalidOperationException("unexpected account operation");
        }
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(JsonSerializer.Serialize(new { code = 0, data }), Encoding.UTF8, "application/json")
        };
        if (save) response.Headers.TryAddWithoutValidation("Set-Cookie", "SESSDATA=" + _session + "; Domain=.bilibili.com; Path=/; Secure; HttpOnly");
        return response;
    }

    private static object Video(long id, string title) => new
    {
        id, type = 2, title, duration = 1800, upper = new { name = "测试样本" }
    };
}

public sealed partial class MainWindow
{
    private async Task CheckBilibiliLibraryAsync(Func<string, int, Task> capture)
    {
        var account = App.Services.BilibiliAccount;
        if (!WindowBilibiliFixture.IsEnabled || await account.HasStoredSessionAsync(default))
            throw new InvalidOperationException("expected isolated Bilibili test profile");
        var vm = ViewModel.CloudDrive.Bilibili;
        static async Task Expect(Func<bool> predicate, string stage)
        {
            for (var i = 0; i != 100; i++)
            {
                if (predicate()) return;
                await Task.Delay(50);
            }
            throw new InvalidOperationException("Bilibili fixture " + stage);
        }

        try
        {
            var qr = await account.CreateQrAsync(default);
            foreach (var expected in new[] { BilibiliLoginState.WaitingForScan, BilibiliLoginState.WaitingForConfirmation, BilibiliLoginState.SignedIn })
                if ((await account.PollAsync(qr, default)).State != expected)
                    throw new InvalidOperationException("Bilibili scan states");

            await Expect(() => vm.SignedIn && !vm.Busy && vm.Folders.Count == 2 && vm.Videos.Count == 2, "login, paging and duplicates");
            if (vm.Videos[1].Item.Id != "101" || vm.Folders[0].Id != 12 || vm.HasMore)
                throw new InvalidOperationException("Bilibili selected folder");
            await capture("fixture-favorites", 320);

            vm.Query = "过期请求";
            var previous = vm.SearchCommand.ExecuteAsync(null);
            await WindowBilibiliFixture.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(4));
            vm.SelectedFolder = vm.Folders[1];
            WindowBilibiliFixture.Resume.TrySetResult();
            await previous;
            await Expect(() => !vm.Busy && vm.Videos.Count == 1 && vm.Videos[0].Item.Id == "102" && vm.Query == "", "stale response");

            ViewModel.CloudDrive.SelectBilibili(1);
            await Expect(() => !vm.Busy && vm.Videos.Count == 9 && vm.Videos[0].Item.Id == "ss300", "anime");
            await capture("fixture-following", 320);
            vm.Query = "测试 3";
            await vm.SearchCommand.ExecuteAsync(null);
            if (vm.Videos.Count != 1 || vm.Videos[0].Item.Id != "ss302")
                throw new InvalidOperationException("Bilibili filter results");
            ViewModel.CloudDrive.SelectBilibili(2);
            await Expect(() => !vm.Busy && vm.Videos.Count == 9 && vm.Videos[0].Item.Id == "ss400", "drama");
            await NavigateAsync("settings", false);
            var settings = (SettingsPage)ContentFrame.Content;
            ((ListView)settings.FindName("SettingsSections")).SelectedIndex = 3;
            await Expect(() => ((TextBlock)settings.FindName("BiliStatus")).Text == "离线测试", "shared account");
            await capture("fixture-accounts", 320);
            await NavigateAsync("cloud", false);
            ViewModel.CloudDrive.SelectBilibili(0);
            await Expect(() => !vm.Busy && vm.SignedIn && vm.Videos.Count == 1 && vm.Videos[0].Item.Id == "102", "return to folder");
        }
        finally
        {
            WindowBilibiliFixture.Resume.TrySetResult();
            await account.SignOutAsync(default);
        }
        await Expect(() => vm.NeedsLogin && !vm.Busy && !vm.SignedIn && vm.Folders.Count == 0 && vm.Videos.Count == 0, "logout");
        if (await account.HasStoredSessionAsync(default)) throw new InvalidOperationException("fixture cleanup");
    }
}
