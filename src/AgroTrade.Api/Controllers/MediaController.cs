using AgroTrade.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace AgroTrade.Api.Controllers;

[ApiController]
[Route("api/media")]
[Authorize(Roles = "admin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class MediaController(AgroTradeDbContext db, UploadStorage storage, ILogger<MediaController> logger) : ControllerBase
{
    public record Selection(string Key, string Version);
    public record Usage(string Kind, int Id, string Name);
    private record Image(FileInfo File, List<Usage> Uses)
    {
        public string Version => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{File.Length}:{File.LastWriteTimeUtc.Ticks}:" +
            string.Join(",", Uses.OrderBy(u => u.Kind).ThenBy(u => u.Id).Select(u => $"{u.Kind}/{u.Id}")))));
    }

    private static string[] Links(string? value) =>
        value?.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static string Key(string link)
    {
        var path = Uri.TryCreate(link, UriKind.Absolute, out var url) ? url.AbsolutePath : link.Split('?', '#')[0];
        var index = path.LastIndexOf("/uploads/", StringComparison.OrdinalIgnoreCase);
        return index < 0 ? "" : Uri.UnescapeDataString(path[(index + 9)..]);
    }

    private async Task<Dictionary<string, Image>> Inventory(CancellationToken token)
    {
        var images = storage.Images().ToDictionary(x => x.Key, x => new Image(x.File, []),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        void Add(string? value, Usage usage)
        {
            foreach (var key in Links(value).Select(Key).Distinct(images.Comparer))
                if (images.TryGetValue(key, out var image)) image.Uses.Add(usage);
        }

        foreach (var p in await db.Products.Where(p => p.ImageUrl != null)
                     .Select(p => new { p.Id, p.Name, p.ImageUrl }).ToListAsync(token))
            Add(p.ImageUrl, new("product", p.Id, p.Name));
        foreach (var c in await db.Categories.Where(c => c.ImageUrl != null)
                     .Select(c => new { c.Id, c.Name, c.ImageUrl }).ToListAsync(token))
            Add(c.ImageUrl, new("category", c.Id, c.Name));
        foreach (var item in await db.OrderItems.Where(i => i.ProductImageUrl != null)
                     .Select(i => new { i.Id, i.OrderId, i.ProductImageUrl }).ToListAsync(token))
            Add(item.ProductImageUrl, new("order", item.Id, $"#{item.OrderId}"));
        return images;
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        var images = await Inventory(token);
        return Ok(images.Select(entry => new
        {
            key = entry.Key,
            url = storage.ImageUrl(Request, entry.Key),
            bytes = entry.Value.File.Length,
            modified = entry.Value.File.LastWriteTimeUtc,
            entry.Value.Version,
            entry.Value.Uses
        }).ToArray());
    }

    [HttpPost("delete")]
    public async Task<IActionResult> Delete([FromBody] Selection[] selection, CancellationToken token)
    {
        if (selection.Length is 0 or > 100 || selection.Any(s => s == null || string.IsNullOrWhiteSpace(s.Key)))
            return BadRequest();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlRawAsync(
            "LOCK TABLE \"Products\", \"Categories\", \"OrderItems\" IN SHARE ROW EXCLUSIVE MODE", token);
        var images = await Inventory(token);
        var keys = new HashSet<string>(images.Comparer);
        foreach (var item in selection)
        {
            if (!keys.Add(item.Key) || !images.TryGetValue(item.Key, out var image) || image.Version != item.Version)
                return Conflict();
        }

        var uses = keys.SelectMany(key => images[key].Uses).ToArray();
        int[] Ids(string kind) => uses.Where(u => u.Kind == kind).Select(u => u.Id).Distinct().ToArray();
        string? RemoveLinks(string? value)
        {
            var remaining = Links(value).Where(link => !keys.Contains(Key(link))).ToArray();
            return remaining.Length == 0 ? null : string.Join('|', remaining);
        }
        var products = Ids("product");
        var categories = Ids("category");
        var items = Ids("order");
        foreach (var p in await db.Products.Where(p => products.Contains(p.Id)).ToListAsync(token))
            p.ImageUrl = RemoveLinks(p.ImageUrl);
        foreach (var c in await db.Categories.Where(c => categories.Contains(c.Id)).ToListAsync(token))
            c.ImageUrl = RemoveLinks(c.ImageUrl);
        foreach (var i in await db.OrderItems.Where(i => items.Contains(i.Id)).ToListAsync(token))
            i.ProductImageUrl = RemoveLinks(i.ProductImageUrl);

        // A same-directory rename checks delete access before unlinking any records.
        var staged = new List<FileInfo>();
        var failed = new List<string>();
        try
        {
            foreach (var key in keys)
            {
                var file = images[key].File;
                try
                {
                    await storage.StageDeletionAsync(file, token);
                    staged.Add(file);
                    storage.MarkLegacyImage(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Unable to stage media deletion for {Key}", key);
                    var reason = ex is UnauthorizedAccessException ? "access" :
                        (ex.HResult & 0xffff) is 32 or 33 ? "locked" : "storage";
                    return StatusCode(503, new { reason, key });
                }
            }
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            foreach (var file in staged)
            {
                try { System.IO.File.Delete(file.FullName + ".media-pending"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not remove staged file {Name}", file.Name);
                    failed.Add(Path.GetRelativePath(storage.RootPath, file.FullName).Replace('\\', '/'));
                }
            }
        }
        finally
        {
            foreach (var file in staged)
            {
                var pending = file.FullName + ".media-pending";
                if (System.IO.File.Exists(pending)) System.IO.File.Move(pending, file.FullName);
            }
        }
        return Ok(new { deleted = keys.Count - failed.Count, failed });
    }
}
