using System.Globalization;
using System.Text.Json;
using TV.Services.Link;
using TV.Services.Persistence;

namespace TV.Models;

/// <summary>A work opts in to natural sorting. Pinned episodes belong to one
/// named line and its occurrence. Resolved links never participate in the key.</summary>
internal sealed record EpisodeOrderTarget(string Work,string LineKey,PlaybackLine Line)
{
    internal static EpisodeOrderTarget? Create(string? digest,string site,string id,IReadOnlyList<PlaybackLine> lines,PlaybackLine? line)
    {
        if (line is not { Episodes.Count: > 1 } || string.IsNullOrWhiteSpace(id)) return null;
        var index=0;
        var occurrence=0;
        for (;index<lines.Count && !ReferenceEquals(lines[index],line);index++)
            if (lines[index].Name==line.Name) occurrence++;
        if (index==lines.Count) return null;
        var local=digest is not { Length:64 };
        var work=EpisodeNames.Digest((local ? site : digest)+"\0"+id);
        var lineKey=EpisodeNames.Digest(line.Name+"\0"+occurrence.ToString(CultureInfo.InvariantCulture));
        return new((local ? "local.order." : LinkedChoices.Orders)+work,lineKey,line);
    }

    internal EpisodeOrder Read(DatabaseService database) => Project(database.TryGetCachedSetting(Work));
    internal EpisodeOrder Project(string? entry)
    {
        if (string.IsNullOrEmpty(entry)) return new(Line,null);
        try
        {
            var pins=JsonSerializer.Deserialize<Dictionary<string,string>>(entry);
            return new(Line,pins?.GetValueOrDefault(LineKey) ?? "");
        }
        catch (JsonException) { return new(Line,null); }
    }

    internal string? Update(string? entry,string? code)
    {
        if (code==null) return null;
        Dictionary<string,string> pins=string.IsNullOrEmpty(entry) ? [] : JsonSerializer.Deserialize<Dictionary<string,string>>(entry) ?? [];
        if (code.Length==0) pins.Remove(LineKey);
        else pins[LineKey]=code;
        var text=JsonSerializer.Serialize(pins);
        if (!LinkedChoices.Valid(LinkedChoices.Orders+new string('0',64),text))
            throw new InvalidDataException("当前线路的手选集数过多，请减少勾选数量。");
        return text;
    }
}
