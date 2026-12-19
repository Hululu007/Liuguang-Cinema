using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Vod;

internal static class SearchRegressions
{
    internal static async Task RunAsync(Action<bool,string> check)
    {
        var series = new VodItem { Name="三体",Year="2023",TypeName="电视剧" };
        var animation = new VodItem { Name="三体",Year="2022",TypeName="动画" };
        var movie = new VodItem { Name="深海",Actor="张三体",TypeName="电影" };
        foreach (var (query,first,other) in new[]
        {
            ("三体 2023 电视剧",series,animation), ("三体 2022 动漫",animation,series),
            ("张三体",movie,series),("深海 张三体",movie,series)
        })
        {
            var matcher = new SearchRelevance(query);
            check(matcher.Score(first)>matcher.Score(other),"metadata and credits: "+query);
        }
        foreach (var term in new[] { "ll地球","LIUlangdq","ＬＬＤＱ","流浪地求","流浪地球","流浪地球（4K）","流浪求地" })
        {
            var suggestions = new SearchPredictions(term);
            suggestions.Add(new[]{"无关片名","流浪地球"},1,default);
            check(suggestions.Best().FirstOrDefault()=="流浪地球","offline prediction: "+term);
        }
        check(new SearchRelevance("星際穿越").Title("星际穿越")>=900 &&
              new SearchRelevance("庆余年 第二季").Title("庆余年 第2季")==1400 &&
              new SearchRelevance("庆余年 第二季").Title("庆余年 第3季")==0 &&
              new SearchRelevance("三体").Title("三十")==0 &&
              new SearchRelevance("Intersetllar").Title("Interstellar")>500,
              "typo matching distinguishes seasons and preserves exact editions");
        var rank = new SearchPredictions("三体");
        rank.Add(new[] { "三体：纪念版" },0,default);
        rank.Add(new[] { "三体" },1,default);
        rank.Add(new[] { "三体","https://example.org/a","The Three-Body Problem" },2,default);
        check(rank.Best().SequenceEqual(new[] { "三体","三体：纪念版","The Three-Body Problem" }),"predictions deduplicate across sources");
        foreach (var (input,expected) in new[] { ("三体（2023）","三体"),("流浪地求","流浪地"),("三体 第2季","三体"),("流 浪 地 球","流浪地球") })
            check(new SearchRelevance(input).Alternate()==expected,"empty-only alternate: "+input);
        foreach (var input in new[] { "三体","BV1abc123","1917","https://s.example.org/星际穿越?key=1","/storage/title 2024","@user 2023" })
            check(new SearchRelevance(input).Alternate()==null,"no unsafe or meaningless alternate");
        var calls = 0;
        var original = new CmsResponse();
        var expanded = new CmsResponse { List = [series] };
        bool failed = false;
        using var cancel = new CancellationTokenSource();
        Task<CmsResponse> Fetch(string keyword,CancellationToken token)
        {
            calls++;
            if (keyword=="三体 2023") return Task.FromResult(original);
            if (keyword!="三体") throw new InvalidOperationException();
            if (failed) throw new TimeoutException();
            return Task.FromResult(expanded);
        }
        Task<(CmsResponse Page,bool Expanded)> Query() => SearchAttempts.RunAsync("三体 2023","三体",Fetch,
            TimeSpan.FromSeconds(8),cancel.Token,cancel.Token);
        var hit = await Query();
        check(hit.Expanded && hit.Page==expanded && calls==2,"one alternate query on empty results");
        failed=true;
        check((await Query()).Page==original && calls==4,"a secondary timeout leaves the valid primary empty");
        original.PageCount=2;
        check(!(await Query()).Expanded && calls==5,"never broaden an empty page with more pages");
        original.List.Add(movie);
        original.PageCount=1;
        check((await Query()).Page==original && calls==6,"never replace a native result set");
        original.List.Clear();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = SearchAttempts.RunAsync("三体 2023","三体",async (word,token) =>
        {
            if (word=="三体") { started.TrySetResult(); await Task.Delay(Timeout.Infinite,token); }
            return original;
        },TimeSpan.FromSeconds(5),cancel.Token,cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        cancel.Cancel();
        try { await active; check(false,"canceled alternate must propagate"); }
        catch (OperationCanceledException) { check(true,"canceled alternate prevents stale results"); }
    }
}
