using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace InventoryManager.Core.Tickets;

public static class HappyFoxScreenshots
{
    public const int MaximumBytes = 24_000_000;
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InventoryManager", "HappyFoxScreenshots");
    private static string PathFor(Guid id) => Path.Combine(Folder, id.ToString("N") + ".png");

    public static string Stage(IReadOnlyList<byte[]> images)
    {
        if (images.Count == 0) return "";
        if (images.Sum(image => (long)image.Length) > MaximumBytes) throw new ArgumentException("Screenshots exceed the 24 MB upload limit.");
        Directory.CreateDirectory(Folder);
        var files = new List<string>();
        try
        {
            foreach (var image in images)
            {
                var id = Guid.NewGuid();
                files.Add(id.ToString("N"));
                File.WriteAllBytes(PathFor(id), image);
            }
            return string.Join(";", files);
        }
        catch
        {
            Delete(string.Join(";", files));
            throw;
        }
    }

    public static void Delete(string ids)
    {
        foreach (var value in ids.Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (Guid.TryParseExact(value, "N", out var id))
                try { File.Delete(PathFor(id)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal static HttpContent Content(Dictionary<string, object?> fields, string ids)
    {
        if (ids.Length == 0) return JsonContent.Create(fields);
        var form = new MultipartFormDataContent();
        try
        {
            foreach (var (key, value) in fields)
            {
                var text = value switch
                {
                    null => "",
                    bool flag => flag ? "true" : "false",
                    string plain => plain,
                    JsonElement element => element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : element.GetRawText(),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
                };
                form.Add(new StringContent(text), key);
            }

            long bytes = 0;
            var number = 0;
            foreach (var value in ids.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Guid.TryParseExact(value, "N", out var id)) throw new InvalidDataException("A staged screenshot reference is invalid.");
                var file = new FileInfo(PathFor(id));
                if (!file.Exists) throw new IOException("A screenshot is missing on the original PC. Review the queued update.");
                bytes += file.Length;
                if (bytes > MaximumBytes) throw new IOException("Screenshots exceed the 24 MB upload limit.");
                var content = new StreamContent(file.OpenRead());
                content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(content, "attachments", $"screenshot-{++number}.png");
            }
            return form;
        }
        catch
        {
            form.Dispose();
            throw;
        }
    }
}
