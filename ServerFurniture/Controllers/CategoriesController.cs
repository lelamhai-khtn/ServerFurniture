using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServerFurniture.Data;

namespace ServerFurniture.Controllers;

[ApiController]
[Route("api/[controller]")]
public class CategoriesController : ControllerBase
{
    private readonly FurnitureContext _db;
    private readonly IWebHostEnvironment _webHostEnvironment;

    public class CreateCategoryRequest
    {
        public string CategoryName { get; set; } = string.Empty;
        public IFormFile? ImageUrl { get; set; }
    }

    public record CategoryRequest(string CategoryName, string? ImageUrl = null);

    public CategoriesController(FurnitureContext db, IWebHostEnvironment webHostEnvironment)
    {
        _db = db;
        _webHostEnvironment = webHostEnvironment;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var categories = await _db.Categories.AsNoTracking().ToListAsync();
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        var result = categories.Select(c => new
        {
            c.CategoryId,
            c.CategoryName,
            imageUrl = string.IsNullOrEmpty(c.ImageUrl) ? null : $"{baseUrl}{c.ImageUrl}"
        });

        return Ok(result);
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id)
    {
        var category = await _db.Categories.AsNoTracking().FirstOrDefaultAsync(c => c.CategoryId == id);
        if (category == null) return NotFound();

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var result = new
        {
            category.CategoryId,
            category.CategoryName,
            imageUrl = string.IsNullOrEmpty(category.ImageUrl) ? null : $"{baseUrl}{category.ImageUrl}"
        };

        return Ok(result);
    }

    [Authorize]
    [HttpPost]
    [Consumes("multipart/form-data")]
    public async Task<IActionResult> Create([FromForm] CreateCategoryRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.CategoryName))
            return BadRequest(new { message = "Tên danh mục không được để trống" });

        var categoryName = request.CategoryName.Trim();
        if (categoryName.Length > 100)
            return BadRequest(new { message = "Tên danh mục không được vượt quá 100 ký tự" });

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

        var category = new Category
        {
            CategoryName = categoryName,
            ImageUrl = imageUrl
        };

        _db.Categories.Add(category);
        await _db.SaveChangesAsync();

        return CreatedAtAction(nameof(Get), new { id = category.CategoryId }, new
        {
            category.CategoryId,
            category.CategoryName,
            imageUrl = category.ImageUrl is null ? null : $"{Request.Scheme}://{Request.Host}{category.ImageUrl}"
        });
    }

    [Authorize]
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var category = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == id);
        if (category == null)
            return NotFound(new { message = "Không tìm thấy danh mục" });

        if (await _db.Products.AnyAsync(p => p.CategoryId == id))
            return Conflict(new { message = "Không thể xóa danh mục đang được sản phẩm sử dụng" });

        _db.Categories.Remove(category);
        await _db.SaveChangesAsync();

        return Ok(new { message = "Xóa danh mục thành công" });
    }

    [Authorize]
    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return BadRequest(new { message = "Vui lòng nhập từ khóa tìm kiếm" });

        var categories = await _db.Categories
            .AsNoTracking()
            .Where(c => c.CategoryName.Contains(keyword.Trim()))
            .ToListAsync();

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var result = categories.Select(c => new
        {
            c.CategoryId,
            c.CategoryName,
            imageUrl = string.IsNullOrEmpty(c.ImageUrl) ? null : $"{baseUrl}{c.ImageUrl}"
        });

        return Ok(result);
    }

    [Authorize]
    [HttpPut("{id:int}")]
    [Consumes("multipart/form-data")]
    public async Task<IActionResult> Update(int id, [FromForm] CreateCategoryRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.CategoryName))
            return BadRequest(new { message = "Tên danh mục không được để trống" });

        var categoryName = request.CategoryName.Trim();
        if (categoryName.Length > 100)
            return BadRequest(new { message = "Tên danh mục không được vượt quá 100 ký tự" });

        var category = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == id);
        if (category == null)
            return NotFound(new { message = "Không tìm thấy danh mục" });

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

            category.ImageUrl = $"/images/{fileName}";
        }

        category.CategoryName = categoryName;
        await _db.SaveChangesAsync();

        return Ok(new
        {
            category.CategoryId,
            category.CategoryName,
            imageUrl = category.ImageUrl is null ? null : $"{Request.Scheme}://{Request.Host}{category.ImageUrl}"
        });
    }

    [HttpPost("upload-image")]
    public async Task<IActionResult> UploadImage(IFormFile file)
    {
        if (file == null || file.Length == 0)
            return BadRequest("Vui lòng chọn một hình ảnh");

        var allowedExtensions = new[] { ".jpg", ".jpeg", ".png", ".gif" };
        var fileExtension = Path.GetExtension(file.FileName).ToLower();

        if (!allowedExtensions.Contains(fileExtension))
            return BadRequest("Chỉ hỗ trợ các định dạng: jpg, jpeg, png, gif");

        try
        {
            var uploadsFolder = Path.Combine(_webHostEnvironment.WebRootPath, "images");

            if (!Directory.Exists(uploadsFolder))
                Directory.CreateDirectory(uploadsFolder);

            var fileName = Guid.NewGuid().ToString() + fileExtension;
            var filePath = Path.Combine(uploadsFolder, fileName);

            using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            var imageUrl = $"/images/{fileName}";
            return Ok(new { imageUrl });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { message = "Lỗi khi upload hình ảnh", error = ex.Message });
        }
    }
}
