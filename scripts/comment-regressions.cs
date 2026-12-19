using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Playback;
using TV.Services.AI;
using TV.Services.Cloud;
using TV.Services.Vod.Native;

internal static class CommentRegressions
{
    internal static async Task RunAsync(Action<bool,string> check)
    {
        var json = SubtitleFileCodec.ParseText("""
            {"body":[{"from":"1","to":4,"content":"长对白"},{"from":2.25,"to":3,"content":"短对白"},
                {"from":3,"to":1,"content":"无效"},{"from":-1,"to":2,"content":"无效"}]}
            """,".json");
        var captions=new CaptionTimeline(json);
        check(json.Count==2 && captions.At(2500,1,0)=="长对白\n短对白" &&
            captions.At(3300,1,0)=="长对白" && captions.At(900,1,0)=="" &&
            captions.At(550,1.25,-250)=="长对白" && captions.At(549,1.25,-250)=="" &&
            captions.At(2950,1.25,-250)=="","Chinese JSON subtitles honor overlap, seek, offset and speed");
        var retimed=SubtitleFileCodec.RetimeCues(json,1.25,-250);
        check(SubtitleFileCodec.WriteSrt(retimed).Contains("00:00:00,550 --> 00:00:02,950") &&
            SubtitleFileCodec.RetimeCues(json,1,-3100).Single().Start==TimeSpan.Zero &&
            SubtitleFileCodec.RetimeCues(json,1,-4000).Count==0,"SRT export applies timing exactly once and trims negative cues");
        var lyrics=SubtitleFileCodec.ParseText("[00:01.2][00:22.300]a\n[00:01.20]b\n[00:04]c",".lrc");
        check(lyrics.Count==3 && lyrics[0].Text=="a\nb" && lyrics[0].End.TotalMilliseconds==4000 &&
            lyrics[^1].End.TotalMilliseconds==27300,"LRC repeated timestamps, translations and final duration");
        check(CloudSubtitleFiles.Matches("三体.01","三体.01.zh-Hans.srt") &&
            !CloudSubtitleFiles.Matches("三体.01","三体.01.02.srt") &&
            !CloudSubtitleFiles.Matches("三体.01","三体.010.srt"),"local and cloud sidecars require exact episode stems");

        using var dash=JsonDocument.Parse("""
            {"audio":[{"id":30280,"baseUrl":"https://cdn.example.invalid/192.m4a","bandwidth":192000},
                      {"id":30232,"baseUrl":"https://cdn.example.invalid/132.m4a","bandwidth":132000},
                      {"id":30216,"baseUrl":"file:///local.m4a"}],
             "dolby":{"audio":[{"id":30250,"baseUrl":"https://cdn.example.invalid/eac3.m4a","codecs":"ec-3"}]},
             "flac":{"audio":{"id":30251,"baseUrl":"https://cdn.example.invalid/flac.m4a","codecs":"fLaC"}}}
            """);
        var best=BilibiliVodProvider.RankAudio(dash.RootElement,"auto").Select(t=>t.Key).ToArray();
        check(best.SequenceEqual(new[]{"hires","dolby","192","132"}) &&
            BilibiliVodProvider.RankAudio(dash.RootElement,"132").First().Key=="132" &&
            BilibiliVodProvider.RankAudio(dash.RootElement,"64").First().Key=="hires" &&
            BilibiliVodProvider.RankAudio(default,null).Length==0,
            "DASH audio uses available tracks, falls back to best and ignores non-HTTP entries");
        check(BilibiliPlayback.PreferDash("auto",best) && !BilibiliPlayback.PreferDash("auto",new[]{"132"}) &&
            BilibiliPlayback.PreferDash("192",new[]{"192"}),"prefer DASH when the soundtrack benefits from it");
        var show=new PlaybackRequest
        {
            Item=new VodItem { Name="三体",TypeName="国产剧",Year="2023",Remarks="全30集" },
            Lines=[new PlaybackLine { Episodes=Enumerable.Range(1,30).Select(i=>new Episode { Name=$"第{i}集" }).ToList() }]
        };
        var drama=CommentEdition.FromPlayback(show,"第1集",2700000);
        var animation=MediaMatching.Parse("三体","第1集",0,"2022","国创");
        var search=JsonSerializer.SerializeToElement(new { pubtime=1670688000L,season_type_name="国创" });
        var detail=JsonSerializer.SerializeToElement(new { publish=new { pub_time="2022-12-10" } });
        check(BilibiliVodProvider.PublicationYear(search)==2022 && BilibiliVodProvider.PublicationYear(detail)==2022 &&
            CommentEdition.Year("1670688000000")==2022 && CommentEdition.Year("20231231")==2023 &&
            CommentEdition.Year("not a date")==null,"Bilibili epoch seconds, milliseconds and series dates compare by publication year");
        check(drama.Edition is { Kind:CommentKind.Series, Listed:30, Declared:30 } && drama.CommentKey!=animation.CommentKey &&
            !CommentEdition.Accepts(drama,null,null,BilibiliVodProvider.MediaKind(search,CommentKind.Unknown)) &&
            !CommentEdition.Accepts(drama,1,2022,CommentKind.Unknown) &&
            !CommentEdition.Accepts(drama,1,null,CommentKind.Unknown,15) &&
            !CommentEdition.Accepts(drama,2,2023,CommentKind.Series,30) &&
            CommentEdition.Accepts(drama,1,2023,CommentKind.Series,30),
            "Three Body TV rejects Bilibili animation, another year, shorter cut and another season before ranking");
        check(CommentEdition.Accepts(animation,null,2022,CommentKind.Animation,15) &&
            !CommentEdition.Accepts(animation,null,null,CommentKind.Series,30) &&
            drama.Edition.CompatibleLength(2800000) && !drama.Edition.CompatibleLength(1290000) && drama.Edition.CompatibleLength(0),
            "Edition filters work in both directions and tolerate missing episode lengths");
        show.Item.Remarks="更新到第10集";
        show.Lines[0].Episodes.RemoveRange(10,20);
        var partial=CommentEdition.FromPlayback(show,"第1集",0);
        check(CommentEdition.Accepts(partial,null,2023,CommentKind.Series,30) &&
            AggregateDanmakuMatching.ScoreSeries(partial,"三体",out _,"2023","电视剧",30)>0 &&
            AggregateDanmakuMatching.ScoreSeries(partial,"三体",out _,"2023","动漫",30)==0,
            "A partial listing still matches a complete series on an aggregate source");
        var eps=Enumerable.Range(1,30).Select(i=>new DanDanPlayEpisode(100+i,"三体",$"第{i}集")).ToList();
        var wrong=new DanDanPlayAnimeGroup(10,"三体","国漫",eps.Take(15).ToArray(),2022);
        var right=new DanDanPlayAnimeGroup(20,"三体","电视剧",eps,2023);
        check(DanDanPlayService.PickBestEpisode([wrong],drama,"第1集",0)==null &&
            DanDanPlayService.PickBestEpisode([wrong,right],drama,"第1集",0)?.Episode.EpisodeId==101,
            "DanDanPlay chooses the drama, never its animated namesake");
        var gap=MediaMatching.Parse("三体","第2集",1,"2023","国产剧");
        var shortList=new[]{new AggregateEpisode("1","第1集",1),new AggregateEpisode("3","第3集",3)};
        var numbered=shortList.Select(e=>JsonSerializer.SerializeToElement(new { title=e.Title })).ToArray();
        check(AggregateDanmakuMatching.SelectEpisode(shortList,gap,"第2集",1)==null &&
            DanDanPlayService.PickBestEpisode([right with { Episodes=[eps[0],eps[2]] }],gap,"第2集",1)==null &&
            BilibiliVodProvider.SelectEpisode(numbered,gap,"第2集",1).ValueKind==JsonValueKind.Undefined &&
            AggregateDanmakuMatching.SelectEpisode([new("x","序幕",null),new("y","风暴",null)],gap,"第2集",1)?.Id=="y",
            "Numerical gaps do not silently select another episode, unnamed lists keep an index fallback");
        var advanced=DanmakuService.ParseContent("""
            <i><d p="0,7,25,16777215">[341,219,"1-0",4,"位置",90,0,682,438,2000,1000]</d>
            <d p="1,7,25,16777215">[999,999,"0-2",90,"降级",999,0]</d>
            <d p="2,8,25,0">test</d><d p="3,9,25,0">test</d></i>
            """);
        var motion=advanced[0].Position!;
        check(advanced.Length==2 && advanced[1].Mode==DanmakuMode.Top &&
            motion is { Valid:true,X:.5f,Y:.5f,EndX:1,EndY:1,Rotation:90 } &&
            motion.Progress(.5)==0 && motion.Progress(2)==.5f && motion.Progress(3)==1 && motion.Opacity(2)==.5f,
            "Advanced text interpolates opacity and delayed movement without accepting scripts");
        var place=motion.Placement(400,24,320,100,4);
        check(Math.Abs(place.Scale-.25)<.001 && Math.Abs(place.Y+12-50)<.001 &&
            JsonSerializer.Deserialize<DanmakuEntry>(JsonSerializer.Serialize(advanced[0]))==advanced[0],
            "Rotated text stays within coverage and survives disk-cache round trip");
        var started=new List<string>();
        var recovered=await DanmakuSourceOrder.MatchWithinAsync(["bilibili","aggregate","dandanplay"],async (name,ct)=>
        {
            started.Add(name);
            if (name!="dandanplay") await Task.Delay(Timeout.Infinite,ct);
            return ([new DanmakuEntry(1,"最后的有效来源",0xffffff)],"第三类命中");
        },TimeSpan.FromMilliseconds(12),TimeSpan.FromMilliseconds(500),default);
        check(recovered.Comments?.Count==1 && started.Count==3 && !recovered.HadTransientFailure,
            "Slow first and second categories cannot starve a ready third choice");
        using var stop=new CancellationTokenSource();
        try
        {
            await DanmakuSourceOrder.MatchDetailedAsync(["bilibili","dandanplay"],async (name,ct)=>
            {
                stop.Cancel();
                await Task.Delay(10000,ct);
                return (Array.Empty<DanmakuEntry>(),name);
            },stop.Token);
            check(false,"A canceled lookup must not fall through");
        }
        catch (OperationCanceledException) { check(true,"A canceled lookup cannot populate a negative cache"); }
    }
}
