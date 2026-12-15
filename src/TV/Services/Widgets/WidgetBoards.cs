using System.Text.Json;
using TV.Services.Persistence;

namespace TV.Services.Widgets;

// A shelf binds to an installed version, never to a script URL from a synced setting.
// Only explicit choices can be restored. Search terms and free text are transient.
internal sealed record WidgetShelf(string Package, string Module, string Digest, string Title,
    int Layout = 0, int Size = 1, bool Numbered = false, bool Caption = true,
    Dictionary<string, string>? Filters = null, int Span = 1000, int ArtHeight = 0)
{
    internal bool Matches(WidgetPackage p) => p.Info.Id == Package && p.Digest == Digest;

    internal Dictionary<string,string> Arguments(WidgetModule module)
    {
        var values = new Dictionary<string,string>();
        foreach (var field in module.Fields)
            if (Filters != null && Filters.TryGetValue(field.Name, out var value) && field.IsVisible &&
                field.Options.Any(o => o.Value == value)) values[field.Name] = value;
        return values;
    }
}

internal sealed record WidgetBoard(string Name, WidgetShelf[] Sections);

internal sealed record WidgetBoards(WidgetBoard[] Pages, int Selected)
{
    private static string FileName => Path.Combine(AppPaths.Root, "widget-boards.json");
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal static async Task<WidgetBoards> ReadAsync(CancellationToken token)
    {
        await Gate.WaitAsync(token);
        try
        {
            if (!File.Exists(FileName)) return new([CinemaCollection.Create()], 0);
            await using var input = File.OpenRead(FileName);
            if (input.Length > 2097152) throw new InvalidDataException("自定义页文件过大");
            var data = await JsonSerializer.DeserializeAsync<WidgetBoards>(input, cancellationToken: token);
            if (data?.Pages is not { Length: <= 24 } || data.Pages.Any(page =>
                page?.Name is not { Length: > 0 and <= 40 } || page.Sections is not { Length: <= 24 } ||
                page.Sections.Any(s => s?.Title is not { Length: > 0 and <= 120 } || s.Layout is < 0 or > 7 ||
                    s.Span is < 200 or > 1000 || s.ArtHeight is < 0 or > 560 || s.Size is < 0 or > 2 || s.Package == null || s.Module == null || s.Digest == null)))
                throw new InvalidDataException("自定义页面格式无效");
            return data with { Selected = Math.Clamp(data.Selected, 0, Math.Max(0, data.Pages.Length - 1)) };
        }
        finally { Gate.Release(); }
    }

    internal async Task SaveAsync(CancellationToken token)
    {
        if (Pages.Length > 24 || Pages.Any(p => p.Sections.Length > 24))
            throw new InvalidDataException("最多 24 个页面，每页最多 24 个栏目");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this);
        if (bytes.Length > 2097152) throw new InvalidDataException("栏目参数过多");
        await Gate.WaitAsync(token);
        var temp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, FileName, true);
        }
        finally { Gate.Release(); File.Delete(temp); }
    }
}
