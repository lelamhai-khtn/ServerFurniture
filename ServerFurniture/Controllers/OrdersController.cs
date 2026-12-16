using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServerFurniture.Data;
using System.Security.Claims;

namespace ServerFurniture.Controllers;

[ApiController]
[Authorize]
[Route("api/[controller]")]
public class OrdersController : ControllerBase
{
    private const string WaitingStatus = "Chờ xác nhận";
    private const string DeliveredStatus = "Đã giao";
    private const string CancelledStatus = "Đã hủy";

    private readonly FurnitureContext _db;
    private readonly IConfiguration _configuration;

    public OrdersController(FurnitureContext db, IConfiguration configuration)
    {
        _db = db;
        _configuration = configuration;
    }

    private int GetUserId()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (!int.TryParse(userId, out var parsedUserId))
            throw new UnauthorizedAccessException("Token không chứa user ID hợp lệ.");
        return parsedUserId;
    }

    // POST /api/orders
    [HttpPost]
    public async Task<IActionResult> CreateOrder([FromBody] CreateOrderRequest request)
    {
        if (request?.CartIds == null || request.CartIds.Count == 0)
            return BadRequest(new { message = "Danh sách sản phẩm không được để trống" });
        if (string.IsNullOrWhiteSpace(request.ShippingAddress))
            return BadRequest(new { message = "Địa chỉ giao hàng không được để trống" });

        var userId = GetUserId();
        var cartIds = request.CartIds.Distinct().ToArray();
        var cartItems = await _db.Carts
            .Where(item => item.UserId == userId && cartIds.Contains(item.CartId))
            .Include(item => item.Product)
            .ToListAsync();

        if (cartItems.Count != cartIds.Length)
            return NotFound(new { message = "Không tìm thấy đầy đủ sản phẩm trong giỏ hàng của bạn" });

        var gateway = string.IsNullOrWhiteSpace(request.PaymentGateway) ? "COD" : request.PaymentGateway.Trim();
        var isSepay = gateway.Equals("Sepay", StringComparison.OrdinalIgnoreCase);
        var order = new Order
        {
            UserId = userId,
            OrderStatus = WaitingStatus,
            ShippingAddress = request.ShippingAddress.Trim(),
            DeliveryDate = request.DeliveryDate,
            DeliveryTimeSlot = request.DeliveryTimeSlot,
            CreatedAt = DateTime.UtcNow
        };

        foreach (var cartItem in cartItems)
        {
            var price = cartItem.Product.DiscountPrice ?? cartItem.Product.Price;
            order.TotalAmount += price * cartItem.Quantity;
            order.OrderItems.Add(new OrderItem
            {
                Order = order,
                ProductId = cartItem.ProductId,
                ProductName = cartItem.Product.ProductName,
                Quantity = cartItem.Quantity,
                UnitPrice = price,
                Color = cartItem.Product.Color,
                UpholsteryMaterial = cartItem.Product.UpholsteryMaterial
            });
        }

        var payment = new Payment
        {
            Order = order,
            PaymentGateway = gateway,
            PaymentStatus = isSepay ? "Chờ thanh toán" : "Chưa thanh toán"
        };
        order.Payment = payment;

        _db.Orders.Add(order);
        _db.Carts.RemoveRange(cartItems);
        await _db.SaveChangesAsync();

        string? qrCodeUrl = null;
        string? bank = null;
        string? accountNumber = null;
        string? transferContent = null;
        if (isSepay)
        {
            bank = _configuration["Sepay:Bank"] ?? "MBBank";
            accountNumber = _configuration["Sepay:AccountNumber"] ?? "0985257578";
            transferContent = $"{_configuration["Sepay:Prefix"] ?? "DH"}{order.OrderId}";
            var amount = (long)Math.Round(order.TotalAmount);
            qrCodeUrl = $"https://qr.sepay.vn/img?acc={Uri.EscapeDataString(accountNumber)}&bank={Uri.EscapeDataString(bank)}&amount={amount}&des={Uri.EscapeDataString(transferContent)}";
        }

        return Ok(new
        {
            message = "Tạo đơn hàng thành công",
            orderId = order.OrderId,
            orderStatus = order.OrderStatus,
            totalAmount = order.TotalAmount,
            shippingAddress = order.ShippingAddress,
            payment = new { payment.PaymentId, payment.PaymentGateway, payment.PaymentStatus, qrCodeUrl, bank, accountNumber, transferContent },
            createdAt = order.CreatedAt
        });
    }

    // GET /api/orders/delivered
    [HttpGet("delivered")]
    public Task<IActionResult> GetDeliveredOrders() => GetOrdersAsync(DeliveredStatus);

    // GET /api/orders/cancelled
    [HttpGet("cancelled")]
    public Task<IActionResult> GetCancelledOrders() => GetOrdersAsync(CancelledStatus);

    // GET /api/orders/active
    [HttpGet("active")]
    public Task<IActionResult> GetActiveOrders() => GetOrdersAsync(excludeDeliveredAndCancelled: true);

    private async Task<IActionResult> GetOrdersAsync(string? status = null, bool excludeDeliveredAndCancelled = false)
    {
        var userId = GetUserId();
        var query = _db.Orders.AsNoTracking().Where(order => order.UserId == userId);

        if (excludeDeliveredAndCancelled)
        {
            query = query.Where(order => order.OrderStatus == null ||
                (order.OrderStatus != DeliveredStatus && order.OrderStatus != CancelledStatus));
        }
        else if (status != null)
        {
            query = query.Where(order => order.OrderStatus == status);
        }

        var orders = await query.OrderByDescending(order => order.CreatedAt)
            .Select(order => new
            {
                order.OrderId,
                order.OrderStatus,
                order.TotalAmount,
                order.ShippingAddress,
                order.DeliveryDate,
                order.DeliveryTimeSlot,
                PaymentGateway = order.Payment != null ? order.Payment.PaymentGateway : "COD",
                PaymentStatus = order.Payment != null ? order.Payment.PaymentStatus : "Chưa thanh toán",
                order.CreatedAt,
                ItemCount = order.OrderItems.Count,
                Items = order.OrderItems.Select(item => new
                {
                    item.OrderItemId, item.ProductId, item.ProductName, item.Quantity,
                    item.UnitPrice, item.Color, item.UpholsteryMaterial,
                    ItemTotal = item.Quantity * item.UnitPrice
                }).ToList()
            }).ToListAsync();

        return Ok(new { count = orders.Count, orders });
    }

    // DELETE /api/orders/{id}
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> CancelOrder(int id)
    {
        var userId = GetUserId();
        var order = await _db.Orders.FirstOrDefaultAsync(item => item.OrderId == id && item.UserId == userId);
        if (order == null)
            return NotFound(new { message = "Không tìm thấy đơn hàng" });
        if (order.OrderStatus != WaitingStatus)
            return BadRequest(new { message = "Chỉ có thể hủy đơn hàng đang chờ xác nhận" });

        order.OrderStatus = CancelledStatus;
        await _db.SaveChangesAsync();
        return Ok(new { message = "Hủy đơn hàng thành công", orderId = order.OrderId, orderStatus = order.OrderStatus });
    }
}

public class CreateOrderRequest
{
    public List<int>? CartIds { get; set; }
    public string? ShippingAddress { get; set; }
    public DateOnly? DeliveryDate { get; set; }
    public string? DeliveryTimeSlot { get; set; }
    public string? PaymentGateway { get; set; }
}
