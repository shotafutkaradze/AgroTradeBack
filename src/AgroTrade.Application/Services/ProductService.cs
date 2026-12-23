using AgroTrade.Application.Abstractions;
using AgroTrade.Contracts.Products;
using AgroTrade.Domain.Enums;
using AgroTrade.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace AgroTrade.Application.Services;

public interface IProductService
{
    Task<IReadOnlyList<ProductDto>> GetAsync(string? search, bool includeHidden, CancellationToken cancellationToken, int? take = null, bool offersOnly = false, bool mixCategories = false);
    Task<ProductDto?> GetByIdAsync(int id, CancellationToken cancellationToken);
    Task<ProductDto> CreateAsync(CreateProductRequest request, CancellationToken cancellationToken);
    Task<ProductDto?> UpdateAsync(int id, CreateProductRequest request, CancellationToken cancellationToken);
    Task<ProductDto?> UpdateVisibilityAsync(int id, bool isHidden, CancellationToken cancellationToken);
}

public class ProductService(IAgroTradeDbContext dbContext) : IProductService
{
    public async Task<IReadOnlyList<ProductDto>> GetAsync(string? search, bool includeHidden, CancellationToken cancellationToken, int? take = null, bool offersOnly = false, bool mixCategories = false)
    {
        IQueryable<Product> query = dbContext.Products.AsNoTracking()
            .Include(product => product.Brand)
            .Include(product => product.Category);

        if (!includeHidden)
        {
            query = query.Where(product => !product.IsHidden);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var normalizedSearch = search.Trim().ToLower();
            query = query.Where(product =>
                product.Name.ToLower().Contains(normalizedSearch) ||
                (product.Sku != null && product.Sku.ToLower().Contains(normalizedSearch)) ||
                (product.Brand != null && product.Brand.Name.ToLower().Contains(normalizedSearch)) ||
                (product.CategoryNames != null && product.CategoryNames.ToLower().Contains(normalizedSearch)));
        }

        if (offersOnly)
        {
            query = query.Where(product => product.RegularPrice > product.SalePrice &&
                product.SalePrice > 0 && (product.Price ?? product.RegularPrice) > 0 &&
                (product.Price ?? product.RegularPrice) < product.RegularPrice);
        }

        if (mixCategories && !offersOnly)
        {
            // Shuffle lightweight IDs, then fetch full details only for the selected cards.
            var candidates = await query.Select(p => new { p.Id, p.CategoryId, p.CategoryNames })
                .ToArrayAsync(cancellationToken);
            Random.Shared.Shuffle(candidates);
            var groups = candidates.GroupBy(p => p.CategoryId?.ToString() ?? "name:" + p.CategoryNames)
                .Select(group => new Queue<int>(group.Select(p => p.Id))).ToArray();
            Random.Shared.Shuffle(groups);
            var ids = new List<int>();
            var count = Math.Min(candidates.Length, Math.Clamp(take ?? 8, 1, 100));
            while (ids.Count < count)
            {
                foreach (var group in groups)
                {
                    if (group.TryDequeue(out var id)) ids.Add(id);
                    if (ids.Count == count) break;
                }
            }
            if (ids.Count == 0) return [];
            var cards = await query.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
            return ids.Where(cards.ContainsKey).Select(id => ToDto(cards[id])).ToList();
        }

        var ordered = offersOnly
            ? query.OrderByDescending(product => (product.RegularPrice - (product.Price ?? product.RegularPrice)) / product.RegularPrice)
                .ThenByDescending(product => product.UpdatedAt)
            : query.OrderByDescending(product => product.UpdatedAt);

        query = ordered.ThenBy(product => product.Name).ThenBy(product => product.Id);
        if (take is int limit)
        {
            query = query.Take(Math.Clamp(limit, 1, 100));
        }

        var products = await query.ToListAsync(cancellationToken);

        return products.Select(ToDto).ToList();
    }

    public async Task<ProductDto?> GetByIdAsync(int id, CancellationToken cancellationToken)
    {
        var product = await dbContext.Products
            .AsNoTracking()
            .Include(product => product.Brand)
            .Include(product => product.Category)
            .FirstOrDefaultAsync(product => product.Id == id, cancellationToken);

        return product is null ? null : ToDto(product);
    }

    public async Task<ProductDto> CreateAsync(CreateProductRequest request, CancellationToken cancellationToken)
    {
        Validate(request);

        var now = DateTimeOffset.UtcNow;
        var product = new Product
        {
            Name = request.Name.Trim(),
            Slug = string.IsNullOrWhiteSpace(request.Slug) ? ToSlug(request.Name) : ToSlug(request.Slug),
            Sku = ResolveSku(request),
            Price = request.Price,
            RegularPrice = request.RegularPrice,
            SalePrice = request.SalePrice,
            StockStatus = request.StockStatus.ToStockStatusOrNull() ?? StockStatus.InStock,
            StockQuantity = request.StockQuantity,
            Description = request.Description,
            ShortDescription = request.ShortDescription,
            ImageUrl = request.ImageUrl,
            VideoUrl = request.VideoUrl,
            BrandId = request.BrandId,
            CategoryId = request.CategoryId,
            CategoryNames = request.CategoryNames,
            SpecificationsJson = request.SpecificationsJson,
            CreatedAt = now,
            UpdatedAt = now
        };

        dbContext.Products.Add(product);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (product.Sku is null)
        {
            product.Sku = product.Id.ToString();
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return await GetByIdAsync(product.Id, cancellationToken) ?? ToDto(product);
    }

    public async Task<ProductDto?> UpdateAsync(int id, CreateProductRequest request, CancellationToken cancellationToken)
    {
        Validate(request);

        var product = await dbContext.Products.FirstOrDefaultAsync(product => product.Id == id, cancellationToken);
        if (product is null)
        {
            return null;
        }

        product.Name = request.Name.Trim();
        product.Slug = string.IsNullOrWhiteSpace(request.Slug) ? ToSlug(request.Name) : ToSlug(request.Slug);
        product.Sku = ResolveSku(request) ?? product.Id.ToString();
        product.Price = request.Price;
        product.RegularPrice = request.RegularPrice;
        product.SalePrice = request.SalePrice;
        product.StockStatus = request.StockStatus.ToStockStatusOrNull() ?? StockStatus.InStock;
        product.StockQuantity = request.StockQuantity;
        product.Description = request.Description;
        product.ShortDescription = request.ShortDescription;
        product.ImageUrl = request.ImageUrl;
        product.VideoUrl = request.VideoUrl;
        product.BrandId = request.BrandId;
        product.CategoryId = request.CategoryId;
        product.CategoryNames = request.CategoryNames;
        product.SpecificationsJson = request.SpecificationsJson;
        product.UpdatedAt = DateTimeOffset.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);
        return await GetByIdAsync(product.Id, cancellationToken) ?? ToDto(product);
    }

    public async Task<ProductDto?> UpdateVisibilityAsync(int id, bool isHidden, CancellationToken cancellationToken)
    {
        var product = await dbContext.Products.FirstOrDefaultAsync(product => product.Id == id, cancellationToken);
        if (product is null)
        {
            return null;
        }

        product.IsHidden = isHidden;
        product.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return await GetByIdAsync(product.Id, cancellationToken) ?? ToDto(product);
    }

    private static string? ResolveSku(CreateProductRequest request)
    {
        var sku = request.Sku?.Trim();
        if (string.IsNullOrEmpty(sku) && !string.IsNullOrWhiteSpace(request.SpecificationsJson))
        {
            try
            {
                using var specs = System.Text.Json.JsonDocument.Parse(request.SpecificationsJson);
                var rows = specs.RootElement;
                if (rows.ValueKind == System.Text.Json.JsonValueKind.Array && rows.GetArrayLength() > 0)
                {
                    var last = rows[rows.GetArrayLength() - 1];
                    if (last.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        last.TryGetProperty("value", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String)
                        sku = value.GetString()?.Trim();
                }
            }
            catch (System.Text.Json.JsonException)
            {
                throw new ArgumentException("Invalid product specifications.");
            }
        }
        if (sku?.Length > 200) throw new ArgumentException("SKU cannot exceed 200 characters.");
        return string.IsNullOrEmpty(sku) ? null : sku;
    }

    private static void Validate(CreateProductRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.VideoUrl) &&
            (!Uri.TryCreate(request.VideoUrl, UriKind.Absolute, out var video) ||
             video.Scheme != Uri.UriSchemeHttps || !video.IsDefaultPort || video.UserInfo.Length != 0 ||
             video.Host is not ("youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtu.be" or
                 "facebook.com" or "www.facebook.com" or "m.facebook.com" or "fb.watch")))
            throw new ArgumentException("Use a YouTube or Facebook HTTPS video link.");

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Product name is required.");
        }

        if (request.Price < 0 || request.RegularPrice < 0 || request.SalePrice < 0 || request.StockQuantity < 0)
        {
            throw new ArgumentException("Price and stock values cannot be negative.");
        }
    }

    private static string ToSlug(string value)
    {
        var chars = value
            .Trim()
            .ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray();

        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private static ProductDto ToDto(Product product)
    {
        return new ProductDto(
            product.Id,
            product.Name,
            product.Slug,
            product.Permalink,
            product.Sku,
            product.Price,
            product.RegularPrice,
            product.SalePrice,
            product.StockStatus?.ToValue(),
            product.StockQuantity,
            product.Description,
            product.ShortDescription,
            product.ImageUrl,
            product.BrandId,
            product.Brand is null ? null : new ProductBrandDto(product.Brand.Id, product.Brand.Name),
            product.CategoryId,
            product.CategoryNames,
            product.Category is null ? null : new ProductCategoryDto(product.Category.Id, product.Category.Name, product.Category.ParentId),
            product.SpecificationsJson,
            product.IsHidden,
            product.CreatedAt,
            product.UpdatedAt,
            product.VideoUrl);
    }
}
