using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using TV.Services.Http;
using System.Threading;
using System.Threading.Tasks;
using TV.Services.Widgets;

internal static class WidgetRegressions
{
    private sealed class FailConnectOnce(Exception error) : HttpMessageHandler
    {
        public int Count;
        public bool Verified;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (++Count == 1) return Task.FromException<HttpResponseMessage>(error);
            Verified = request.Options.TryGetValue(SourceHttpClient.RecheckWidgetDns, out var retry) && retry &&
                request.RequestUri?.AbsoluteUri == "https://example.com/data" && request.Headers.Accept.ToString() == "application/json";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static async Task VerifyNetworkRetryAsync(Action<bool, string> check, CancellationToken token)
    {
        foreach (var (method, error, expected) in new (HttpMethod, Exception, int)[]
        {
            (HttpMethod.Get, new TaskCanceledException("connect", new TimeoutException()), 2),
            (HttpMethod.Get, new HttpRequestException(HttpRequestError.SecureConnectionError, "invalid certificate"), 1),
            (HttpMethod.Get, new OperationCanceledException(), 1),
            (HttpMethod.Post, new TaskCanceledException("connect", new TimeoutException()), 1)
        })
        {
            var handler = new FailConnectOnce(error);
            using var client = new HttpClient(handler);
            using var request = new HttpRequestMessage(method, "https://example.com/data");
            request.Headers.Accept.ParseAdd("application/json");
            bool success = false;
            try
            {
                using var response = await WidgetNetwork.SendRuntimeAsync(client, request, token);
                success = response.IsSuccessStatusCode;
            }
            catch (Exception ex) when (ex == error || ex.InnerException == error) { }
            check(handler.Count == expected && (expected == 1 ? !success : success && handler.Verified),
                $"widget {method} {error.GetType().Name} uses {expected} connection attempt(s)");
        }
        var external = IPAddress.Parse("1.1.1.1");
        check(SourceHttpClient.CanRecheckWidgetDns("example.com", [external]) &&
            !SourceHttpClient.CanRecheckWidgetDns("example.com", [external, IPAddress.Loopback]) &&
            !SourceHttpClient.CanRecheckWidgetDns("localhost", [external]) &&
            !SourceHttpClient.CanRecheckWidgetDns("1.1.1.1", [external]),
            "widget DNS recovery cannot replace a private, mixed, local or literal destination");
    }

    internal static async Task ProbeAsync(string path, int selected, int categoryIndex)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = limit.Token;
        await using var input = File.OpenRead(path);
        if (input.Length is 0 or > WidgetWorker.MaxSource) throw new InvalidDataException("Expected 1-524288 bytes.");
        var bytes = new byte[input.Length];
        await input.ReadExactlyAsync(bytes, token);
        var local = await WidgetStore.PreviewAsync(System.Text.Encoding.UTF8.GetString(bytes), "", token);
        var modules = local.Info.Modules;
        Console.WriteLine($"Preview: {modules.Length} modules, SHA-256 {local.Digest}");
        for (var i = 0; i < modules.Length; i++)
        {
            var module = modules[i];
            var function = new string(module.Function.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '$' or '_').Take(100).ToArray());
            Console.WriteLine($"  {i + 1} {function} ({module.Fields.Count(f => f.IsVisible)} inputs)");
        }
        if (selected == 0) return;
        if (selected < 1 || selected > modules.Length) throw new ArgumentOutOfRangeException(nameof(selected));
        await WidgetStore.SaveAsync(local, null, token);
        try
        {
            var result = await WidgetStore.RunAsync(local, modules[selected - 1], new Dictionary<string,string>(), 1, token);
            if (modules[selected - 1].IsCategory)
            {
                Console.WriteLine($"Module {selected}: {result.Length} categories");
                if (categoryIndex == 0) return;
                if (categoryIndex < 1 || categoryIndex > result.Length || result[categoryIndex - 1].Category is not { } category)
                    throw new InvalidDataException("No matching category.");
                var targets = category.Targets(local.Info);
                if (targets.Length != 1)
                    throw new InvalidDataException($"Expected one content module. Found {targets.Length}. Choose one in the application.");
                var target = targets[0];
                Console.WriteLine($"Category {categoryIndex} -> module {Array.IndexOf(modules, target) + 1}");
                result = await WidgetStore.RunAsync(local, target, category.Inputs(target), 1, token, category);
            }
            else if (categoryIndex != 0) throw new InvalidDataException("Select a category module first.");
            Console.WriteLine($"Result: {result.Length} media items, {result.Count(m => m.Poster.Length > 0)} posters");
        }
        finally { await WidgetStore.RemoveAsync(local, CancellationToken.None); }
    }

    internal static async Task RunAsync(Action<bool, string> check, bool verifyNetwork, bool verifyPublished)
    {
        var ct = CancellationToken.None;
        check(WidgetWorker.ResponseIssue(401, "https://api.themoviedb.org/3/movie/popular") == "tmdb-auth" &&
            WidgetWorker.ResponseIssue(401, "https://api.themoviedb.org.example.com") == "auth" &&
            WidgetWorker.ResponseIssue(403, "https://example.org") == "forbidden" &&
            WidgetWorker.ResponseIssue(429, "https://example.org") == "rate" &&
            WidgetWorker.ResponseIssue(503, "https://example.org") == "upstream" &&
            WidgetWorker.ResponseIssue(200, "https://example.org") == null,
            "widget service errors distinguish missing authorization, access, rate and server failures without exposing URLs");
        await VerifyNetworkRetryAsync(check, ct);
        if (verifyNetwork)
        {
            var catalog = await WidgetNetwork.DownloadAsync("https://raw.githubusercontent.com/InchStudio/ForwardWidgets/master/forward-widgets.fwd", ct);
            check(WidgetFormat.Catalog(catalog).Length > 0, "Forward public FWD can be fetched and parsed");
            var calendar = await WidgetNetwork.SendAsync("https://api.bgm.tv/calendar", null, default, 2097152, ct);
            check(calendar.Code == 200, "public calendar responds through the pinned networking layer");
        }
        async Task Reject(Func<Task> action, string purpose)
        {
            try { await action(); }
            catch (InvalidDataException) { check(true, purpose); return; }
            check(false, purpose);
        }
        await Reject(() => WidgetNetwork.DownloadAsync("http://example.org/catalog.js", ct), "widget installation requires TLS");
        await Reject(() => WidgetNetwork.DownloadAsync("https://127.0.0.1/catalog.js", ct), "widget installation rejects local destinations before a proxy lookup");
        await Reject(() => WidgetNetwork.DownloadAsync("https://example.org/catalog.js?q=x", ct), "widget installation rejects parameterized sources");
        await Reject(() => WidgetNetwork.FetchPosterAsync("https://localhost/image.jpg", ct), "component artwork blocks local addresses");
        await Reject(() => WidgetNetwork.FetchPosterAsync("file:///c:/image.jpg", ct), "component artwork blocks local files");
        var art = WidgetFormat.Media(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("""
            [{"title":"剧集","description":"剧集","posterPath":"http://lain.bgm.tv/pic/a.jpg"},
             {"title":"其他","posterPath":"http://lain.bgm.tv.invalid/b.jpg"},
             {"title":"其他","posterPath":"http://localhost/c.jpg"}]
            """));
        check(art is [{ Poster: "https://lain.bgm.tv/pic/a.jpg", Summary: "" }, { Poster: "" }, { Poster: "" }],
            "Only promote legacy Bangumi artwork to HTTPS and do not repeat titles as summaries");
        const string source = """
            var WidgetMetadata = {id:"org.test", name:"兼容", version:"1.0", globalParams:[{name:"lang",type:"language"}],
              modules:[{functionName:"load",title:"列表",params:[{name:"page",type:"page",startPage:0},
              {name:"offset",type:"offset"},{name:"size",type:"count",value:8},
              {name:"area",type:"enum",enumOptions:[{title:"日本",value:"JP"}]},
              {name:"q",type:"string",required:true}]}],search:{functionName:"lookup"}};
            async function load(params) {
              let doc = Widget.dom.parse("<b data-id='foo'>电影</b>");
              const node = Widget.dom.select(doc,"b")[0];
              return [{title:Widget.dom.text(node),posterPath:"file:///tmp/logo",description:
                [Widget.dom.attr(node,"data-id"),params.page,params.offset,params.lang,params.area,params.q].join(",")}];
            }
            async function lookup({keyword}) {return [{name:keyword,posterPath:"/abc.jpg"}]}
            """;
        const string origin = "https://example.org/a.js";
        foreach (var denied in new[] {"file:///a","https://localhost/x","http://127.1","http://[::1]/",
            "https://10.0.1.1","https://x.local/","https://x.test:4123/","https://user@host.com/","http://169.254.169.254/",
            "http://x.localhost./", "http://[64:ff9b::a00:1]/", "http://[::ffff:c0a8:1]/", "https://[2002:7f00:1::1]/"})
            check(!WidgetNetwork.IsAllowed(denied), "widget rejects " + denied);
        await Reject(() => WidgetStore.FromListingAsync(WidgetStore.Featured[0] with { Url = origin }, ct),
            "a list cannot borrow a bundled identity from a different address");
        var pkg = await WidgetStore.PreviewAsync(source, origin, ct);
        check(pkg.Info.Title == "兼容" && pkg.Info.Modules.Length == 2, "Capy module and Forward search metadata");
        await WidgetStore.SaveAsync(pkg, null, ct);
        var module = pkg.Info.Modules[0];
        await Reject(() => WidgetStore.RunAsync(pkg, module, new Dictionary<string,string>(), 1, ct), "widget validates required fields");
        var list = await WidgetStore.RunAsync(pkg, module, new Dictionary<string,string>{{"q","词"}}, 2, ct);
        check(list.Single() is {Title:"电影", Poster:"",Summary:"foo,1,8,zh-CN,JP,词"}, "async module, DOM, global, options, zero page, offset and poster validation");
        var search = await WidgetStore.RunAsync(pkg, pkg.Info.Modules[1], new Dictionary<string,string>{{"keyword","银幕"}},1,ct);
        check(search.Single() is {Title:"银幕",Poster:"https://image.tmdb.org/t/p/w342/abc.jpg"}, "Forward search and relative image path");
        var changed = await WidgetStore.PreviewAsync(source.Replace("1.0","1.1"), origin, ct);
        await Reject(() => WidgetStore.SaveAsync(changed, null, ct), "duplicate ID cannot replace an installation");
        await Reject(() => WidgetStore.SaveAsync(changed with { Origin="https://example.org/b" }, pkg, ct), "update cannot change origin");
        await Reject(() => WidgetStore.PreviewAsync(source, origin, ct, "wrong.id"), "reject unexpected catalog identity");
        await Reject(() => WidgetStore.PreviewAsync(source, origin, ct, "org.test","00"), "reject catalog digest mismatch");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await WidgetStore.ReadAsync(cancelled.Token); throw new InvalidOperationException("cancelled catalog read"); }
            catch (OperationCanceledException) { check(true, "cancelling a catalog read releases the store"); }
            try { await WidgetStore.SaveAsync(changed, pkg, cancelled.Token); throw new InvalidOperationException("cancelled install"); }
            catch (OperationCanceledException) { check((await WidgetStore.ReadAsync(ct)).Single().Digest == pkg.Digest, "cancelling before commit preserves installed widget"); }
        }
        var readers = Enumerable.Range(0, 4).Select(_ => WidgetStore.ReadAsync(ct)).ToArray();
        await WidgetStore.SaveAsync(changed, pkg, ct);
        check((await Task.WhenAll(readers)).All(read => read.Length == 1 && (read[0].Digest == pkg.Digest || read[0].Digest == changed.Digest)),
            "concurrent catalog refreshes see a complete installation");
        await Reject(() => WidgetStore.SaveAsync(pkg, changed, ct), "no downgrade on update");
        await Reject(() => WidgetStore.RunAsync(pkg, module, new Dictionary<string,string>{{"q","词"}},1,ct), "stale update cannot launch old source");
        check((await WidgetStore.ReadAsync(ct)).Single().Digest == changed.Digest, "update persists and rejected downgrade leaves data intact");
        await WidgetStore.RemoveAsync(changed, ct);
        check((await WidgetStore.ReadAsync(ct)).Length == 0, "widget removal");
        const string selector = """
            var WidgetMetadata = {id:"org.dom",title:"影片",modules:[
                {functionName:"library.filter",title:"网页"},{functionName:"library.recall",title:"缓存"},
                {functionName:"constructor"},{functionName:"Object.keys"},{type:"stream",functionName:"play"}]};
            var library = {
                async filter(){
                  const $ = Widget.html.load('<article><a data-genre="movie" href="/info">影片</a></article>');
                  const rows = $("article").map((i, el) => {
                    const a = $(el).find("a").first();
                    return {title:a.text(),posterUrl:"//example.org/cover.jpg",subTitle:a.data("genre")};
                  }).get();
                  const doc = Widget.dom.parse('<span class="release featured" id="v">2025</span>');
                  const n = Widget.dom.select(doc,"span")[0];
                  Widget.storage.set("last",[n.tag,n.text,n.html,n.id,n.attrs.class,n.classes.length].join("/"));
                  Widget.dom.remove(doc);
                  return {list:rows};
                },
                async recall(){return [{title:await Widget.storage.getAsync("last","无记录")}]}
            };
            function play(){}
            """;
        var parsed = await WidgetStore.PreviewAsync(selector, "", ct);
        check(parsed.Info.Modules.Length == 2, "nested own functions only, built-ins and stream modules excluded");
        await WidgetStore.SaveAsync(parsed, null, ct);
        var blank = new Dictionary<string,string>();
        var rendered = await WidgetStore.RunAsync(parsed, parsed.Info.Modules[0], blank, 1, ct);
        check(rendered.Single() is { Title:"影片", Subtitle:"movie", Poster:"https://example.org/cover.jpg" },
            "Forward HTML selection and CapyPlayer posterUrl work without exposing host objects");
        var remembered = await WidgetStore.RunAsync(parsed, parsed.Info.Modules[1], blank, 1, ct);
        check(remembered.Single().Title == "span/2025/2025/v/release featured/2", "DOM node fields and per-component session storage");
        await WidgetStore.RemoveAsync(parsed, ct);
        const string compatibility = """
            const WidgetMetadata = {
                id:"test.languages",title:"Playlist",i18n:{ZH_hans:{Playlist:"片单",List:"订阅",Topic:"主题",Tokyo:"东京"},
                    zh:{Featured:"精选"}}, modules:[{functionName:"source",title:"List",timeoutMs:1400,params:[
                        {name:"topic",type:"input",label:"Topic",placeholders:["Tokyo",{value:"SF",title:"旧金山"}]},
                        {name:"country",type:"enum",enumValues:["JP","US"],belongTo:[{paramName:"topic",value:["Tokyo"]}]},
                        {name:"tag",type:"string",required:true,belongTo:{paramName:"country",value:"JP"}},
                        {name:"a",type:"string",value:"A",belongTo:{paramName:"b",value:"B"}},
                        {name:"b",type:"string",value:"B",belongTo:{paramName:"a",value:"A"}}]}]};
            async function source(p){
                Widget.storage.set("topic",p.topic);
                Widget.sharedCache.set("channels","color","blue");
                const $ = Widget.html.load("<main data-movie-id=123><b>A</b><b class='x'>B</b><i>C</i><s>广告</s></main>");
                $("main").find("s").remove();
                return {data:{results:[{original_name:Widget.i18n("Featured"),poster_path:"/1.jpg",release_date:"2026-06-01",
                    overview:[Widget.storage.keys().join(""), Widget.sharedCache.get("channels","color"),
                        $("b").not(".x").next().text(), $("i").prev().text(), $("b").eq(1).parent().data("movieId"),
                        $("i").closest("main").text(), $("b").filter(".x").is("b"), $("main").children("b").length,
                        Object.keys(p).sort().join(".")].join("/")}]}};
            }
            """;
        var compat = await WidgetStore.PreviewAsync(compatibility, "", ct);
        var mod = compat.Info.Modules.Single();
        check(compat.Info.Title == "片单" && mod.Title == "订阅" && mod.TimeoutSeconds == 2 && mod.Fields[0].Label == "主题" &&
            mod.Fields[0].Suggestions is [{ Name:"东京", Value:"Tokyo" }, { Name:"旧金山", Value:"SF" }],
            "localize labels and suggestions without translating submitted values");
        await WidgetStore.SaveAsync(compat, null, ct);
        await Reject(() => WidgetStore.RunAsync(compat, mod, new Dictionary<string,string> { ["topic"] = "Tokyo" }, 1, ct),
            "nested dependencies only require active fields");
        var advanced = await WidgetStore.RunAsync(compat, mod, new Dictionary<string,string> { ["topic"] = "SF", ["country"] = "JP" }, 1, ct);
        check(advanced.Single() is { Title:"精选", Poster:"https://image.tmdb.org/t/p/w342/1.jpg", Subtitle:"2026-06-01",
            Summary:"topic/blue/B/B/123/ABC/true/2/topic" }, "localized results, DOM traversal, hidden and cyclic field isolation");
        await WidgetStore.RemoveAsync(compat, ct);
        var common = await WidgetStore.PreviewAsync("""
            module.exports = { WidgetMetadata: {id:"test.exports",name:"导出",modules:[{functionName:"list"}]},
            list: () => [{title:Widget.sharedCache.get("channels","color") || "未共享"}]};
            """, "", ct);
        await WidgetStore.SaveAsync(common, null, ct);
        check((await WidgetStore.RunAsync(common, common.Info.Modules.Single(), blank, 1, ct)).Single().Title == "未共享",
            "explicit CommonJS export with cache isolated from other installations");
        await WidgetStore.RemoveAsync(common, ct);
        check(WidgetWorker.PreserveJsonIds("""{"a":9007199254740991,"b":9007199254740992,"c":-9007199254740992,"d":12345678901234567890123,"e":"嵌入9007199254740992"}""")
            == """{"a":9007199254740991,"b":"9007199254740992","c":"-9007199254740992","d":"12345678901234567890123","e":"嵌入9007199254740992"}""",
            "keep exact large IDs without rewriting small numbers or quoted titles");
        await Reject(() => WidgetStore.PreviewAsync("FWENC1\nopaque", "", ct), "encrypted Forward files explain the missing plaintext format");
        await WidgetStore.SaveAsync(parsed, null, ct);
        check((await WidgetStore.RunAsync(parsed, parsed.Info.Modules[1], blank, 1, ct)).Single().Title == "无记录",
            "removal purges per-component session storage");
        await WidgetStore.RemoveAsync(parsed, ct);
        await Reject(() => WidgetWorker.EvaluateAsync("async function check(){ await fetch('http://localhost/'); return [] }", "check", "{}", ct),
            "fetch shares the same network restrictions");
        await Reject(() => WidgetStore.PreviewAsync("var WidgetMetadata={title:'bad',modules:[{functionName:'absent'}]}", "", ct), "widget missing named function");
        await Reject(() => WidgetStore.PreviewAsync("while(true){}", "", ct), "unbounded script stopped by worker");
        await Reject(() => WidgetWorker.EvaluateAsync("async function test(){await Widget.http.get('http://127.0.0.1/');return []}", "test", "{}", ct), "private network blocked inside JS bridge");
        var globals = await WidgetWorker.EvaluateAsync("function test(){return [typeof System,typeof require,typeof process,typeof importNamespace]}", "test","{}", ct);
        check(globals.EnumerateArray().All(v=>v.GetString()=="undefined"),"no CLR, Node globals or imports");
        using var cancellation = new CancellationTokenSource(80);
        try { await WidgetWorker.EvaluateAsync("async function wait(){return new Promise(()=>{})}", "wait", "{}", cancellation.Token); check(false,"cancellation"); }
        catch (OperationCanceledException) { check(true,"cancelling an unfinished promise terminates the child"); }
        var entries = WidgetFormat.Catalog("""{"widgets":[{"id":"x","url":"https://example.org/module.js","title":"x"},{"id":"z","url":"https://127.0.0.1/","title":"z"}]}""");
        check(entries.Single().Id == "x", "Forward FWD catalog and network guard");
        check(WidgetFormat.Catalog("""[{"id":"a","title":"A","url":"https://example.org/a.js"},{"id":"a","title":"B","url":"https://example.org/b.js"},{"id":"c","title":"C","url":"https://example.org/c.js?q=1"}]""")
            is [{Title:"A"}], "bare listing arrays ignore duplicate IDs and unusable download links");
        var categoryFixture = await WidgetStore.PreviewAsync("""
            const WidgetMetadata = { id:"test.genre", title:"目录", modules:[
              {id:"letters", type:"category", functionName:"letters"},
              {type:"search", functionName:"find", params:[{name:"genre"},{name:"filter"}]},
              {functionName:"contents", params:[{name:"genre"},{name:"page",type:"page"},
                {name:"limit",type:"constant",value:"safe"}]},
              {functionName:"other",params:[{name:"year"}]}
            ]};
            function find(){return []}
            function other(){return []}
            function letters(){return [
              {id:"j",name:"爵士",icon:"http://127.0.0.1/poster",params:{genre:"jazz",filter:15,page:6,limit:"unsafe",constructor:"no"}},
              {name:"悬疑",params:{genre:"mystery"},moduleId:"find"},
              {name:"其他",params:{filter:100}}, {name:"空"}
            ]}
            function contents(p){return [{title:[p.genre,p.filter,p.page,p.limit,typeof p.filter,Object.hasOwn(p,'constructor')].join('/')}];}
            """, "", ct);
        await WidgetStore.SaveAsync(categoryFixture, null, ct);
        try
        {
            var info = categoryFixture.Info;
            var categories = await WidgetStore.RunAsync(categoryFixture, info.Modules[0], blank, 1, ct);
            var jazz = categories[0].Category!;
            var target = jazz.Targets(info).Single();
            check(info.Modules[0].IsCategory && categories.Length == 4 && categories[0].Poster == "" && target.Function == "contents",
                "category navigation chooses a compatible list, never search, and rejects private icons");
            check(categories[1].Category!.Targets(info).Length == 0 &&
                  categories[2].Category!.Targets(info).Length == 2 && categories[3].Category!.Targets(info).Length == 0,
                "unknown, ambiguous and empty category targets do not dispatch an arbitrary function");
            var splitGenres = WidgetFormat.Media(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                """[{"id":"t","name":"历史","params":{"media_type":"tv","with_genres":"36"}}]"""), true).Single().Category!;
            var genreSelector = target with
            {
                Fields = [target.Fields[0] with { Name = "tv_genre" }, target.Fields[0] with { Name = "movie_genre" }]
            };
            var typed = splitGenres.Inputs(genreSelector);
            check(typed.Count == 1 && typed["tv_genre"] == "36",
                "shared genre filter feeds only the matching television or film field");
            var media = await WidgetStore.RunAsync(categoryFixture, target, jazz.Inputs(target), 2, ct, jazz);
            check(media.Single().Title == "jazz/15/2/safe/number/false" && media[0].Category == null,
                "category carries scalar filters but preserves real pagination and target constants");
        }
        finally { await WidgetStore.RemoveAsync(categoryFixture, ct); }
        foreach (var listing in WidgetStore.Featured)
        {
            var featured = await WidgetStore.FromListingAsync(listing, ct);
            check(featured.Info.Id == listing.Id, $"built-in {listing.Id} preview offline");
            if (listing.Resource == "double")
            {
                var proxy = new WidgetProxy("socks5://127.0.0.1:7890","qa-user","qa-value");
                proxy.Save(featured);
                try
                {
                    var protectedText = WidgetProxy.Read(featured)!;
                    var restored = WidgetProxy.Decode(protectedText);
                    check(!protectedText.Contains("qa-value") && restored.Username == "qa-user" &&
                        restored.Password == "qa-value" && restored.Endpoint().Port == 7890 &&
                        WidgetProxy.Read(featured with { Digest = "next" }) == null,
                        "Widget proxy settings are encrypted and isolated by installation digest");
                }
                finally { WidgetProxy.Clear(featured); }
                await Reject(() => Task.FromResult(new WidgetProxy("http://example.com:80","user","test").Endpoint()),
                    "Remote proxy authentication requires transport encryption");
            }
            if (verifyPublished)
            {
                // Only valid on the release commit after main has been pushed. Exercise
                // the actual public endpoint, preview and disk commit using a test-only
                // older version. Never overwrite an existing installation.
                using var online = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var token = online.Token;
                check(await WidgetStore.CheckUpdateAsync(featured, token) == null,
                    $"{listing.Id} public script matches this build, including across CRLF/LF checkouts");
                var previous = await WidgetStore.PreviewAsync($$"""
                    var WidgetMetadata = {id:"{{listing.Id}}",title:"升级验证",version:"0.0.1",
                        modules:[{title:"验证",functionName:"empty"}]};
                    function empty(){return []}
                    """, listing.Url, token, listing.Id);
                var installed = previous;
                await WidgetStore.SaveAsync(previous, null, token);
                try
                {
                    var update = await WidgetStore.CheckUpdateAsync(previous, token)
                        ?? throw new InvalidDataException("Missing online update for " + listing.Id);
                    check(update.Source.ReplaceLineEndings("\n") == featured.Source.ReplaceLineEndings("\n") &&
                        update.Info.Version == featured.Info.Version &&
                        (await WidgetStore.ReadAsync(token)).Single(p => p.Info.Id == listing.Id).Digest == previous.Digest,
                        $"{listing.Id} previews a matching remote update and retains the old version until accepted");
                    await WidgetStore.SaveAsync(update, previous, token);
                    installed = update;
                    check((await WidgetStore.ReadAsync(token)).Single(p => p.Info.Id == listing.Id).Digest == update.Digest,
                        $"{listing.Id} online update committed and reloaded");
                }
                finally { await WidgetStore.RemoveAsync(installed, CancellationToken.None); }
            }
            if (verifyNetwork || listing.Resource is "film" or "double" or "sound" or "city")
            {
                await WidgetStore.SaveAsync(featured, null, ct);
                var page = await WidgetStore.RunAsync(featured, featured.Info.Modules[0], new Dictionary<string,string>(), 1, ct);
                check(page.Length > 0, $"widget {listing.Id} returned {page.Length} real items");
                if (listing.Resource is "calendar" or "series")
                {
                    if (listing.Resource == "calendar")
                    {
                        var ranked = await WidgetStore.RunAsync(featured, featured.Info.Modules.Single(m=>m.Id=="popular"),blank,1,ct);
                        var days = await WidgetStore.RunAsync(featured,featured.Info.Modules.Single(m=>m.Id=="days"),blank,1,ct);
                        check(ranked.Length > 0 && days.Length == 7 && days[0].Category!.Targets(featured.Info).Single().Id == "week",
                            "Bangumi ranked calendar and weekday drill-down");
                    }
                    var posters = page.Where(item => item.Poster.Length > 0).Select(item => item.Poster).ToArray();
                    check(posters.Length > 0, $"widget {listing.Id} exposes {posters.Length} public HTTPS posters");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var bytes = await WidgetNetwork.FetchPosterAsync(posters[0], timeout.Token);
                    check(bytes.Length > 100, $"widget {listing.Id} fetched a valid image via isolated image transport");
                }
                await WidgetStore.RemoveAsync(featured, ct);
            }
        }
        if (verifyNetwork)
        {
            const string exampleRoot = "https://raw.githubusercontent.com/InchStudio/ForwardWidgets/d7a78c88a8b1a0be431a1d6bacfa5072f8d535db/widgets/";
            foreach (var (name, hash, function) in new[]
            {
                ("bangumi", "A0D2FD66A8B062324AF05A91A9DCD6F4AF45AE195F0BDC9797F21D72838CA297", "trending"),
                ("trendingmedia", "3719C56AE98B040876F059251390EABB49CA8B9052F5109632A84F2008E62FAC", "trendingMovies")
            })
            {
                var example = await WidgetStore.FromListingAsync(new WidgetListing("forward." + name, name, "",
                    exampleRoot + name + ".js", hash), ct);
                var entry = example.Info.Modules.Single(m => m.Function == function);
                check(example.Digest == hash, $"Forward sample {name} has a pinned digest and {example.Info.Modules.Length} data sources");
                await WidgetStore.SaveAsync(example, null, ct);
                try
                {
                    var rows = await WidgetStore.RunAsync(example, entry, blank, 1, ct);
                    check(rows.Length > 0, $"Forward {function} returned {rows.Length} real media items");
                }
                finally { await WidgetStore.RemoveAsync(example, ct); }
            }
        }
    }
}
