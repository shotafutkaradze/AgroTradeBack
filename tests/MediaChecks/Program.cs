using System.Text.Json;
using AgroTrade.Api;
using AgroTrade.Api.Controllers;
using AgroTrade.Domain.Models;
using AgroTrade.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

// Run against an empty disposable PostgreSQL database.
var connection = Environment.GetEnvironmentVariable("MEDIA_TEST_DB") ?? throw new Exception("Set MEDIA_TEST_DB");
await using var db = new AgroTradeDbContext(new DbContextOptionsBuilder<AgroTradeDbContext>().UseNpgsql(connection).Options);
if (!await db.Database.EnsureCreatedAsync()) throw new Exception("Use a fresh test database");
var temp = Directory.CreateTempSubdirectory("media-test-");
try
{
    var builder = WebApplication.CreateBuilder();
    builder.Configuration["Storage:UploadsPath"] = temp.FullName;
    builder.Environment.WebRootPath = Path.Combine(temp.FullName, "legacy-webroot");
    var oldFolder = Path.Combine(builder.Environment.WebRootPath, "uploads", "products");
    Directory.CreateDirectory(oldFolder);
    var samples = args.Length == 0 ? new[] { "legacy.png" } : args.Select(p => Path.GetFileName(p)!).ToArray();
    if (args.Length == 0) File.WriteAllText(Path.Combine(oldFolder, samples[0]), "legacy");
    else foreach (var sample in args) File.Copy(sample, Path.Combine(oldFolder, Path.GetFileName(sample)));
    var storage = new UploadStorage(builder.Configuration, builder.Environment);
    storage.Initialize();
    var controller = new MediaController(db, storage, NullLogger<MediaController>.Instance)
    {
        ControllerContext = new() { HttpContext = new DefaultHttpContext() }
    };
    controller.Request.Scheme = "https";
    controller.Request.Host = new HostString("test.invalid");
    const string first = "products/a.jpg", next = "products/b.png", unused = "categories/c.webp";
    foreach (var file in new[] { first, next, unused }) File.WriteAllText(Path.Combine(temp.FullName, file), "test");
    var link = storage.ImageUrl(controller.Request, first);
    var other = storage.ImageUrl(controller.Request, next);
    db.Products.Add(new Product { Name = "one", Slug = "one", ImageUrl = link + "|" + other });
    db.Categories.Add(new Category { Name = "category", ImageUrl = link });
    db.Orders.Add(new Order { OrderNumber = "test", Items = [new OrderItem { ProductImageUrl = link }] });
    await db.SaveChangesAsync();

    async Task<MediaController.Selection> Photo(string key, int count)
    {
        var response = (OkObjectResult)await controller.List(default);
        var data = JsonSerializer.SerializeToElement(response.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var photo = data.EnumerateArray().Single(p => p.GetProperty("key").GetString() == key);
        if (photo.GetProperty("uses").GetArrayLength() != count) throw new Exception("Incorrect usage");
        return new(key, photo.GetProperty("version").GetString()!);
    }
    foreach (var sample in samples)
    {
        var key = "products/" + sample;
        if (await controller.Delete([await Photo(key, 0)], default) is not OkObjectResult)
            throw new Exception("Unused legacy image deletion failed");
        storage.Initialize();
        if (storage.Images().Any(i => i.Key == key)) throw new Exception("Legacy image was restored");
        Console.WriteLine($"Removed unused image and verified restart: {sample}");
    }
    var stale = await Photo(first, 3);
    db.Products.Add(new Product { Name = "two", Slug = "two", IsHidden = true, ImageUrl = "/uploads/" + first });
    await db.SaveChangesAsync();
    if (await controller.Delete([stale], default) is not ConflictResult) throw new Exception("Stale confirmation accepted");
    if (await controller.Delete([new("../a.jpg", "")], default) is not ConflictResult) throw new Exception("Unexpected path accepted");
    if (OperatingSystem.IsWindows())
    {
        using (var locked = File.Open(Path.Combine(temp.FullName, unused), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (await controller.Delete([await Photo(first, 4), await Photo(unused, 0)], default)
                is not ObjectResult { StatusCode: 503 }) throw new Exception("Locked file was not detected");
        }
        db.ChangeTracker.Clear();
        await Photo(first, 4);
        File.SetAttributes(Path.Combine(temp.FullName, first), FileAttributes.ReadOnly);
    }
    if (await controller.Delete([await Photo(first, 4), await Photo(unused, 0)], default) is not OkObjectResult)
        throw new Exception("Delete failed");
    db.ChangeTracker.Clear();
    if (storage.Images().Single().Key != next || (await db.Products.SingleAsync(p => p.Name == "one")).ImageUrl != other ||
        (await db.Products.SingleAsync(p => p.Name == "two")).ImageUrl != null ||
        (await db.Categories.SingleAsync()).ImageUrl != null || (await db.OrderItems.SingleAsync()).ProductImageUrl != null)
        throw new Exception("Unexpected remaining links");
    Console.WriteLine("Media checks passed");
    var catalog = new AgroTrade.Application.Services.ProductService(db);
    db.Products.AddRange(Enumerable.Range(1, 12).Select(n => new Product
    {
        Name = $"card-{n}", Slug = $"card-{n}", CategoryNames = $"group-{n % 4}"
    }));
    await db.SaveChangesAsync();
    var selections = new HashSet<string>();
    for (var attempt = 0; attempt < 10; attempt++)
    {
        var cards = await catalog.GetAsync(null, false, default, 8, mixCategories: true);
        if (cards.Select(p => p.Id).Distinct().Count() != 8 || cards.Any(p => p.IsHidden) ||
            cards.Take(5).Select(p => p.CategoryNames).Distinct().Count() != 5)
            throw new Exception("Invalid homepage selection");
        selections.Add(string.Join(",", cards.Select(p => p.Id)));
    }
    if (selections.Count < 2) throw new Exception("Homepage selection did not change");
    Console.WriteLine("Homepage selection checks passed");
}
finally { temp.Delete(true); }
