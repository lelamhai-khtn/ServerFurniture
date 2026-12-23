using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServerFurniture.Data;
using System.Security.Claims;

namespace ServerFurniture.Controllers;

[ApiController]
[Authorize]
[Route("api/[controller]")]
public class ProductsController : ControllerBase
{
    private readonly FurnitureContext _db;
    private readonly IWebHostEnvironment _webHostEnvironment;

    public class CreateProductRequest
    {
        public int CategoryId { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string? Description { get; set; }
        public IFormFile? ImageUrl { get; set; }
        public decimal Price { get; set; }
        public decimal? DiscountPrice { get; set; }
        public int? StockQuantity { get; set; }
        public string? Color { get; set; }
        public string? UpholsteryMaterial { get; set; }
        public double LengthCm { get; set; }
        public double WidthCm { get; set; }
        public double HeightCm { get; set; }
        public double WeightKg { get; set; }
        public string BaseMaterial { get; set; } = string.Empty;
    }

    public ProductsController(FurnitureContext db, IWebHostEnvironment webHostEnvironment)
    {
        _db = db;
        _webHostEnvironment = webHostEnvironment;
    }

    private int? GetUserId()
    {
        var value = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        return int.TryParse(value, out var userId) ? userId : null;
    }

    private async Task<HashSet<int>> GetWishlistedProductIdsAsync(IEnumerable<int> productIds)
    {
        var userId = GetUserId();
        var ids = productIds.Distinct().ToList();

        if (!userId.HasValue || ids.Count == 0)
            return new HashSet<int>();

        return await _db.Wishlists
            .AsNoTracking()
            .Where(w => w.UserId == userId.Value && ids.Contains(w.ProductId))
            .Select(w => w.ProductId)
            .ToHashSetAsync();
    }

    private static object MapProductResponse(Product p, string baseUrl, bool isWishlisted = false)
    {
        var discountPercent = (p.Price > 0 && p.DiscountPrice.HasValue && p.DiscountPrice < p.Price)
            ? Math.Round((1 - (p.DiscountPrice.Value / p.Price)) * 100, 2)
            : 0;
        var originalPrice = p.Price;
        var discountPrice = p.DiscountPrice ?? p.Price;

        var imageUrl = !string.IsNullOrEmpty(p.ImageUrl)
            ? $"{baseUrl}{p.ImageUrl}"
            : !string.IsNullOrEmpty(p.Category?.ImageUrl)
                ? $"{baseUrl}{p.Category.ImageUrl}"
                : $"{baseUrl}/images/chair.png";

        return new
        {
            p.ProductId,
            p.ProductName,
            p.Description,
            p.CategoryId,
            categoryName = p.Category?.CategoryName,
            imageUrl,
            discountPercent,
            originalPrice,
            discountPrice,
            p.Color,
            p.UpholsteryMaterial,
            stockQuantity = p.StockQuantity ?? 0,
            p.BaseMaterial,
            p.CreatedAt,
            isWishlisted,
            dimensions = new
            {
                p.LengthCm,
                p.WidthCm,
                p.HeightCm,
                p.WeightKg
            }
        };
    }

    private static object MapPagedProductResponse(Product p, string baseUrl)
    {
        var discountPercent = (p.Price > 0 && p.DiscountPrice.HasValue && p.DiscountPrice < p.Price)
            ? Math.Round((1 - (p.DiscountPrice.Value / p.Price)) * 100, 2)
            : 0;
        var originalPrice = p.Price;
        var discountPrice = p.DiscountPrice ?? p.Price;

        var imageUrl = !string.IsNullOrEmpty(p.ImageUrl)
            ? $"{baseUrl}{p.ImageUrl}"
            : !string.IsNullOrEmpty(p.Category?.ImageUrl)
                ? $"{baseUrl}{p.Category.ImageUrl}"
                : $"{baseUrl}/images/chair.png";

        return new
        {
            p.ProductId,
            p.ProductName,
            p.Description,
            p.CategoryId,
            categoryName = p.Category?.CategoryName,
            imageUrl,
            discountPercent,
            originalPrice,
            discountPrice,
            p.Color,
            p.UpholsteryMaterial,
            stockQuantity = p.StockQuantity ?? 0,
            p.BaseMaterial,
            p.CreatedAt,
            dimensions = new
            {
                p.LengthCm,
                p.WidthCm,
                p.HeightCm,
                p.WeightKg
            }
        };
    }

    /// <summary>
    /// Lấy top các sản phẩm có phần trăm giảm giá (discount) cao nhất (mặc định lấy 3 sản phẩm cho banner)
    /// Endpoint: GET /api/products/top-discounts?limit=3 hoặc GET /api/products/best-deals
    /// </summary>
    [HttpGet("top-discounts")]
    public async Task<IActionResult> GetTopDiscounts([FromQuery] int limit = 3)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        // Lấy danh sách sản phẩm có giảm giá, sắp xếp theo % giảm giá cao nhất
        var products = await _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .Where(p => p.DiscountPrice != null && p.DiscountPrice < p.Price && p.Price > 0)
            .OrderByDescending(p => (p.Price - p.DiscountPrice!.Value) / p.Price)
            .Take(limit)
            .ToListAsync();

        // Fallback: nếu DB chưa có sản phẩm nào có discount > 0, lấy các sản phẩm mới nhất
        if (products.Count == 0)
        {
            products = await _db.Products
                .AsNoTracking()
                .Include(p => p.Category)
                .OrderByDescending(p => p.CreatedAt)
                .Take(limit)
                .ToListAsync();
        }

        var wishlistedProductIds = await GetWishlistedProductIdsAsync(products.Select(p => p.ProductId));
        var result = products.Select(p => MapProductResponse(p, baseUrl, wishlistedProductIds.Contains(p.ProductId)));
        return Ok(result);
    }

    [HttpPost]
    [Consumes("multipart/form-data")]
    public async Task<IActionResult> Create([FromForm] CreateProductRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ProductName))
            return BadRequest(new { message = "Tên sản phẩm không được để trống" });

        var productName = request.ProductName.Trim();
        if (productName.Length > 255)
            return BadRequest(new { message = "Tên sản phẩm không được vượt quá 255 ký tự" });

        if (request.CategoryId <= 0)
            return BadRequest(new { message = "CategoryId không hợp lệ" });

        var category = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == request.CategoryId);
        if (category == null)
            return BadRequest(new { message = "Danh mục không tồn tại" });

        if (request.Price <= 0)
            return BadRequest(new { message = "Giá sản phẩm phải lớn hơn 0" });

        if (string.IsNullOrWhiteSpace(request.BaseMaterial))
            return BadRequest(new { message = "Chất liệu sản phẩm không được để trống" });

        if (request.BaseMaterial.Trim().Length > 100)
            return BadRequest(new { message = "Chất liệu sản phẩm không được vượt quá 100 ký tự" });

        if (request.Color?.Length > 50)
            return BadRequest(new { message = "Màu sắc không được vượt quá 50 ký tự" });

        if (request.UpholsteryMaterial?.Length > 100)
            return BadRequest(new { message = "Chất liệu bọc không được vượt quá 100 ký tự" });

        if (request.StockQuantity < 0)
            return BadRequest(new { message = "Số lượng tồn kho không được nhỏ hơn 0" });

        if (request.DiscountPrice < 0 || request.DiscountPrice >= request.Price)
            return BadRequest(new { message = "Giá giảm phải lớn hơn hoặc bằng 0 và nhỏ hơn giá gốc" });

        string? imageUrl = null;
        if (request.ImageUrl is { Length: > 0 } imageFile)
        {
            var allowedExtensions = new[] { ".jpg", ".jpeg", ".png", ".gif" };
            var fileExtension = Path.GetExtension(imageFile.FileName).ToLowerInvariant();
            if (!allowedExtensions.Contains(fileExtension))
                return BadRequest(new { message = "Chỉ hỗ trợ các định dạng: jpg, jpeg, png, gif" });

            const long maxFileSize = 5 * 1024 * 1024;
            if (imageFile.Length > maxFileSize)
                return BadRequest(new { message = "Kích thước ảnh tối đa 5MB" });

            var webRootPath = _webHostEnvironment.WebRootPath
                ?? Path.Combine(_webHostEnvironment.ContentRootPath, "wwwroot");
            var uploadsFolder = Path.Combine(webRootPath, "images");
            Directory.CreateDirectory(uploadsFolder);

            var fileName = $"{Guid.NewGuid()}{fileExtension}";
            var filePath = Path.Combine(uploadsFolder, fileName);
            await using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await imageFile.CopyToAsync(stream);
            }

            imageUrl = $"/images/{fileName}";
        }

        var product = new Product
        {
            CategoryId = request.CategoryId,
            Category = category,
            ProductName = productName,
            Description = request.Description?.Trim(),
            ImageUrl = imageUrl,
            Price = request.Price,
            DiscountPrice = request.DiscountPrice,
            StockQuantity = request.StockQuantity ?? 0,
            Color = request.Color?.Trim(),
            UpholsteryMaterial = request.UpholsteryMaterial?.Trim(),
            LengthCm = request.LengthCm,
            WidthCm = request.WidthCm,
            HeightCm = request.HeightCm,
            WeightKg = request.WeightKg,
            BaseMaterial = request.BaseMaterial.Trim(),
            CreatedAt = DateTime.UtcNow
        };

        _db.Products.Add(product);
        await _db.SaveChangesAsync();

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var result = MapProductResponse(product, baseUrl);
        return CreatedAtAction(nameof(GetById), new { id = product.ProductId }, result);
    }

    [HttpPut("{id:int}")]
    [Consumes("multipart/form-data")]
    public async Task<IActionResult> Update(int id, [FromForm] CreateProductRequest request)
    {
        var product = await _db.Products
            .Include(p => p.Category)
            .FirstOrDefaultAsync(p => p.ProductId == id);

        if (product == null)
            return NotFound(new { message = "Không tìm thấy sản phẩm" });

        if (request == null || string.IsNullOrWhiteSpace(request.ProductName))
            return BadRequest(new { message = "Tên sản phẩm không được để trống" });

        var productName = request.ProductName.Trim();
        if (productName.Length > 255)
            return BadRequest(new { message = "Tên sản phẩm không được vượt quá 255 ký tự" });

        if (request.CategoryId <= 0)
            return BadRequest(new { message = "CategoryId không hợp lệ" });

        var category = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == request.CategoryId);
        if (category == null)
            return BadRequest(new { message = "Danh mục không tồn tại" });

        if (request.Price <= 0)
            return BadRequest(new { message = "Giá sản phẩm phải lớn hơn 0" });

        if (string.IsNullOrWhiteSpace(request.BaseMaterial))
            return BadRequest(new { message = "Chất liệu sản phẩm không được để trống" });

        if (request.BaseMaterial.Trim().Length > 100)
            return BadRequest(new { message = "Chất liệu sản phẩm không được vượt quá 100 ký tự" });

        if (request.Color?.Length > 50)
            return BadRequest(new { message = "Màu sắc không được vượt quá 50 ký tự" });

        if (request.UpholsteryMaterial?.Length > 100)
            return BadRequest(new { message = "Chất liệu bọc không được vượt quá 100 ký tự" });

        if (request.StockQuantity < 0)
            return BadRequest(new { message = "Số lượng tồn kho không được nhỏ hơn 0" });

        if (request.DiscountPrice < 0 || request.DiscountPrice >= request.Price)
            return BadRequest(new { message = "Giá giảm phải lớn hơn hoặc bằng 0 và nhỏ hơn giá gốc" });

        if (request.ImageUrl is { Length: > 0 } imageFile)
        {
            var allowedExtensions = new[] { ".jpg", ".jpeg", ".png", ".gif" };
            var fileExtension = Path.GetExtension(imageFile.FileName).ToLowerInvariant();
            if (!allowedExtensions.Contains(fileExtension))
                return BadRequest(new { message = "Chỉ hỗ trợ các định dạng: jpg, jpeg, png, gif" });

            const long maxFileSize = 5 * 1024 * 1024;
            if (imageFile.Length > maxFileSize)
                return BadRequest(new { message = "Kích thước ảnh tối đa 5MB" });

            var webRootPath = _webHostEnvironment.WebRootPath
                ?? Path.Combine(_webHostEnvironment.ContentRootPath, "wwwroot");
            var uploadsFolder = Path.Combine(webRootPath, "images");
            Directory.CreateDirectory(uploadsFolder);

            var fileName = $"{Guid.NewGuid()}{fileExtension}";
            var filePath = Path.Combine(uploadsFolder, fileName);
            await using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await imageFile.CopyToAsync(stream);
            }

            product.ImageUrl = $"/images/{fileName}";
        }

        product.CategoryId = request.CategoryId;
        product.Category = category;
        product.ProductName = productName;
        product.Description = request.Description?.Trim();
        product.Price = request.Price;
        product.DiscountPrice = request.DiscountPrice;
        product.StockQuantity = request.StockQuantity ?? 0;
        product.Color = request.Color?.Trim();
        product.UpholsteryMaterial = request.UpholsteryMaterial?.Trim();
        product.LengthCm = request.LengthCm;
        product.WidthCm = request.WidthCm;
        product.HeightCm = request.HeightCm;
        product.WeightKg = request.WeightKg;
        product.BaseMaterial = request.BaseMaterial.Trim();

        await _db.SaveChangesAsync();

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var wishlistedProductIds = await GetWishlistedProductIdsAsync(new[] { product.ProductId });
        var result = MapProductResponse(product, baseUrl, wishlistedProductIds.Contains(product.ProductId));
        return Ok(result);
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.ProductId == id);
        if (product == null)
            return NotFound(new { message = "Không tìm thấy sản phẩm" });

        var cartItems = await _db.Carts
            .Where(c => c.ProductId == id)
            .ToListAsync();
        var wishlistItems = await _db.Wishlists
            .Where(w => w.ProductId == id)
            .ToListAsync();

        _db.Carts.RemoveRange(cartItems);
        _db.Wishlists.RemoveRange(wishlistItems);
        _db.Products.Remove(product);
        await _db.SaveChangesAsync();

        return Ok(new { message = "Xóa sản phẩm thành công" });
    }

    /// <summary>
    /// Lấy danh sách các sản phẩm mới nhất (mặc định lấy 5 sản phẩm mới nhất thuộc bất kỳ category nào)
    /// Endpoint: GET /api/products/newest?limit=5
    /// </summary>
    [HttpGet("newest")]
    public async Task<IActionResult> GetNewArrivals([FromQuery] int limit = 5)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        var products = await _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .OrderByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.ProductId)
            .Take(limit)
            .ToListAsync();

        var wishlistedProductIds = await GetWishlistedProductIdsAsync(products.Select(p => p.ProductId));
        var result = products.Select(p => MapProductResponse(p, baseUrl, wishlistedProductIds.Contains(p.ProductId)));
        return Ok(result);
    }

    /// <summary>
    /// Lấy danh sách sản phẩm (mặc định giới hạn 5 sản phẩm, có thể lọc theo categoryId)
    /// Endpoint: GET /api/products?categoryId=1 hoặc GET /api/products?categoryId=1&limit=5
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] int? categoryId = null, [FromQuery] int limit = 5)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        var query = _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .AsQueryable();

        if (categoryId.HasValue)
        {
            query = query.Where(p => p.CategoryId == categoryId.Value);
        }

        var products = await query
            .OrderByDescending(p => p.CreatedAt)
            .Take(limit)
            .ToListAsync();

        var wishlistedProductIds = await GetWishlistedProductIdsAsync(products.Select(p => p.ProductId));
        var result = products.Select(p => MapProductResponse(p, baseUrl, wishlistedProductIds.Contains(p.ProductId)));
        return Ok(result);
    }

    /// <summary>
    /// Lấy danh sách tất cả sản phẩm theo trang, mỗi trang có 10 sản phẩm.
    /// Endpoint: GET /api/products/all?page=1
    /// </summary>
    [HttpGet("all")]
    public async Task<IActionResult> GetAllPaged([FromQuery] int page = 1)
    {
        if (page < 1)
            return BadRequest(new { message = "Số trang phải lớn hơn hoặc bằng 1" });

        const int pageSize = 10;
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        var query = _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .AsQueryable();

        var totalCount = await query.CountAsync();
        var products = await query
            .OrderByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.ProductId)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var result = products.Select(p => MapPagedProductResponse(p, baseUrl));
        return Ok(new
        {
            page,
            pageSize,
            totalCount,
            totalPages = (int)Math.Ceiling(totalCount / (double)pageSize),
            items = result
        });
    }

    /// <summary>
    /// Tìm kiếm sản phẩm theo tên, có thể lọc theo categoryId và khoảng giá.
    /// Nếu không truyền filter, trả về danh sách sản phẩm mới nhất.
    /// Endpoint: GET /api/products/search?name=sofa&categoryId=1&minPrice=100&maxPrice=500
    /// </summary>
    [HttpGet("search")]
    public async Task<IActionResult> Search(
        [FromQuery] string? name = null,
        [FromQuery] int? categoryId = null,
        [FromQuery] decimal? minPrice = null,
        [FromQuery] decimal? maxPrice = null,
        [FromQuery] int limit = 20)
    {
        if (minPrice.HasValue && maxPrice.HasValue && minPrice > maxPrice)
            return BadRequest(new { message = "Khoảng giá không hợp lệ" });

        if (limit <= 0)
            limit = 20;

        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        var query = _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(name))
        {
            query = query.Where(p => EF.Functions.Like(p.ProductName, $"%{name}%"));
        }

        if (categoryId.HasValue)
        {
            query = query.Where(p => p.CategoryId == categoryId.Value);
        }

        if (minPrice.HasValue)
        {
            query = query.Where(p => p.Price >= minPrice.Value);
        }

        if (maxPrice.HasValue)
        {
            query = query.Where(p => p.Price <= maxPrice.Value);
        }

        var products = await query
            .OrderByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.ProductId)
            .Take(limit)
            .ToListAsync();

        var wishlistedProductIds = await GetWishlistedProductIdsAsync(products.Select(p => p.ProductId));
        var result = products.Select(p => MapProductResponse(p, baseUrl, wishlistedProductIds.Contains(p.ProductId)));
        return Ok(result);
    }

    /// <summary>
    /// Lấy chi tiết một sản phẩm theo ID
    /// Endpoint: GET /api/products/{id}
    /// </summary>
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetById(int id)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        var product = await _db.Products
            .AsNoTracking()
            .Include(p => p.Category)
            .FirstOrDefaultAsync(p => p.ProductId == id);

        if (product == null)
            return NotFound(new { message = "Không tìm thấy sản phẩm" });

        var isWishlistedSet = await GetWishlistedProductIdsAsync(new[] { product.ProductId });
        var result = MapProductResponse(product, baseUrl, isWishlistedSet.Contains(product.ProductId));
        return Ok(result);
    }
}
