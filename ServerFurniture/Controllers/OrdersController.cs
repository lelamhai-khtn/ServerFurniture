using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServerFurniture.Data;
using System.Security.Claims;
using System.Text.Json;

namespace ServerFurniture.Controllers;

[ApiController]
//[Authorize]
[Route("api/[controller]")]
public class OrdersController : ControllerBase
{
    private const string WaitingStatus = "Pending";
    private const string ConfirmedStatus = "Confirmed";
    private const string ProcessingStatus = "Processing";
    private const string ShippingStatus = "Shipping";
    private const string DeliveredStatus = "Delivered";
    private const string CancelledStatus = "Cancelled";
    private static readonly string[] ValidOrderStatuses =
    [
        WaitingStatus,
        ConfirmedStatus,
        ProcessingStatus,
        ShippingStatus,
        DeliveredStatus,
        CancelledStatus
    ];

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
            throw new UnauthorizedAccessException("The token does not contain a valid user ID.");
        return parsedUserId;
    }

    // POST /api/orders
    [HttpPost]
    public async Task<IActionResult> CreateOrder([FromBody] CreateOrderRequest request)
    {
        if (request?.CartIds == null || request.CartIds.Count == 0)
            return BadRequest(new { message = "The product list cannot be empty." });
        if (string.IsNullOrWhiteSpace(request.ShippingAddress))
            return BadRequest(new { message = "The shipping address is required." });

        var userId = GetUserId();
        var cartIds = request.CartIds.Distinct().ToArray();
        var cartItems = await _db.Carts
            .Where(item => item.UserId == userId && cartIds.Contains(item.CartId))
            .Include(item => item.Product)
            .ToListAsync();

        if (cartItems.Count != cartIds.Length)
            return NotFound(new { message = "Not all requested items were found in your cart." });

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
            PaymentStatus = isSepay ? "Waiting for payment" : "Unpaid"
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
            message = "Order created successfully.",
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

    // GET /api/orders/management?status=Shipping&page=2
    [HttpGet("management")]
    public async Task<IActionResult> GetOrdersForManagement(
        [FromQuery] string? status = null,
        [FromQuery] int page = 1)
    {
        if (page < 1)
            return BadRequest(new { message = "Page must be greater than or equal to 1." });

        const int pageSize = 10;
        var requestedStatus = string.IsNullOrWhiteSpace(status) ? WaitingStatus : status.Trim();
        var ordersQuery = _db.Orders
            .AsNoTracking()
            .Where(order => order.OrderStatus == requestedStatus);
        var totalCount = await ordersQuery.CountAsync();
        var skip = (int)Math.Min(((long)page - 1) * pageSize, int.MaxValue);

        var pendingOrders = await ordersQuery
            .OrderByDescending(order => order.CreatedAt)
            .ThenByDescending(order => order.OrderId)
            .Skip(skip)
            .Take(pageSize)
            .Select(order => new
            {
                order.OrderId,
                order.OrderStatus,
                order.TotalAmount,
                order.DeliveryDate,
                order.DeliveryTimeSlot,
                order.ShippingAddress,
                customerFullName = order.User.FullName,
                customerGender = order.User.Gender,
                customerPhone = order.User.Phone,
                paymentStatus = order.Payment != null ? order.Payment.PaymentStatus : null,
                webhookRawData = order.Payment != null ? order.Payment.WebhookRawData : null,
                items = order.OrderItems.Select(item => new
                {
                    item.ProductName,
                    item.Quantity,
                    item.UnitPrice,
                    itemTotal = item.Quantity * item.UnitPrice
                }).ToList()
            })
            .ToListAsync();

        var orders = pendingOrders.Select(order =>
        {
            var paidAmount = GetPaidAmount(order.paymentStatus, order.webhookRawData, order.TotalAmount);
            return new
            {
                order.OrderId,
                order.OrderStatus,
                customerFullName = order.customerFullName,
                customerGender = order.customerGender,
                customerPhone = order.customerPhone,
                products = order.items,
                order.DeliveryDate,
                order.DeliveryTimeSlot,
                order.ShippingAddress,
                amountDue = order.TotalAmount,
                paidAmount,
                outstandingAmount = Math.Max(0m, order.TotalAmount - paidAmount)
            };
        }).ToList();

        return Ok(new
        {
            page,
            pageSize,
            totalCount,
            totalPages = (int)Math.Ceiling(totalCount / (double)pageSize),
            orders
        });
    }

    // GET /api/orders/search?keyword=Nguyen&page=1
    [HttpGet("search")]
    public async Task<IActionResult> SearchOrders(
        [FromQuery] string? keyword,
        [FromQuery] int page = 1)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return BadRequest(new { message = "A customer name or phone number is required." });
        if (page < 1)
            return BadRequest(new { message = "Page must be greater than or equal to 1." });

        const int pageSize = 10;
        var searchTerm = keyword.Trim();
        var searchPattern = $"%{searchTerm}%";
        var ordersQuery = _db.Orders
            .AsNoTracking()
            .Where(order =>
                EF.Functions.Like(order.User.FullName, searchPattern) ||
                (order.User.Phone != null && EF.Functions.Like(order.User.Phone, searchPattern)));

        var totalCount = await ordersQuery.CountAsync();
        var skip = (int)Math.Min(((long)page - 1) * pageSize, int.MaxValue);
        var matchingOrders = await ordersQuery
            .OrderByDescending(order => order.CreatedAt)
            .ThenByDescending(order => order.OrderId)
            .Skip(skip)
            .Take(pageSize)
            .Select(order => new
            {
                order.OrderId,
                order.OrderStatus,
                order.TotalAmount,
                order.DeliveryDate,
                order.DeliveryTimeSlot,
                order.ShippingAddress,
                customerFullName = order.User.FullName,
                customerGender = order.User.Gender,
                customerPhone = order.User.Phone,
                paymentStatus = order.Payment != null ? order.Payment.PaymentStatus : null,
                webhookRawData = order.Payment != null ? order.Payment.WebhookRawData : null,
                items = order.OrderItems.Select(item => new
                {
                    item.ProductName,
                    item.Quantity,
                    item.UnitPrice,
                    itemTotal = item.Quantity * item.UnitPrice
                }).ToList()
            })
            .ToListAsync();

        var orders = matchingOrders.Select(order =>
        {
            var paidAmount = GetPaidAmount(order.paymentStatus, order.webhookRawData, order.TotalAmount);
            return new
            {
                order.OrderId,
                order.OrderStatus,
                customerFullName = order.customerFullName,
                customerGender = order.customerGender,
                customerPhone = order.customerPhone,
                products = order.items,
                order.DeliveryDate,
                order.DeliveryTimeSlot,
                order.ShippingAddress,
                amountDue = order.TotalAmount,
                paidAmount,
                outstandingAmount = Math.Max(0m, order.TotalAmount - paidAmount)
            };
        }).ToList();

        return Ok(new
        {
            page,
            pageSize,
            totalCount,
            totalPages = (int)Math.Ceiling(totalCount / (double)pageSize),
            orders
        });
    }

    private static decimal GetPaidAmount(string? paymentStatus, string? webhookRawData, decimal totalAmount)
    {
        if (!string.IsNullOrWhiteSpace(webhookRawData))
        {
            try
            {
                var payload = JsonSerializer.Deserialize<SepayWebhookPayload>(webhookRawData);
                if (payload?.TransferAmount > 0)
                    return payload.TransferAmount;
            }
            catch (JsonException)
            {
            }
        }

        return string.Equals(paymentStatus, "Đã thanh toán", StringComparison.OrdinalIgnoreCase)
            ? totalAmount
            : 0m;
    }

    // PATCH /api/orders/{id}/status
    [HttpPatch("{id:int}/status")]
    public async Task<IActionResult> UpdateOrderStatus(int id, [FromBody] UpdateOrderStatusRequest? request)
    {
        var requestedStatus = request?.OrderStatus?.Trim();
        if (string.IsNullOrWhiteSpace(requestedStatus))
            return BadRequest(new { message = "OrderStatus is required.", allowedStatuses = ValidOrderStatuses });

        var validStatus = ValidOrderStatuses.FirstOrDefault(status =>
            string.Equals(status, requestedStatus, StringComparison.OrdinalIgnoreCase));
        if (validStatus == null)
            return BadRequest(new { message = "Invalid OrderStatus.", allowedStatuses = ValidOrderStatuses });

        var order = await _db.Orders.FirstOrDefaultAsync(order => order.OrderId == id);
        if (order == null)
            return NotFound(new { message = "Order not found." });

        order.OrderStatus = validStatus;
        await _db.SaveChangesAsync();

        return Ok(new
        {
            message = "Order status updated successfully.",
            orderId = order.OrderId,
            orderStatus = order.OrderStatus
        });
    }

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
                PaymentStatus = order.Payment != null ? order.Payment.PaymentStatus : "Unpaid",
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

    // GET /api/orders/{id}
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetOrderDetail(int id)
    {
        var userId = GetUserId();
        var order = await _db.Orders
            .AsNoTracking()
            .Where(item => item.OrderId == id && item.UserId == userId)
            .Select(item => new
            {
                item.OrderId,
                item.OrderStatus,
                item.TotalAmount,
                item.ShippingAddress,
                item.DeliveryDate,
                item.DeliveryTimeSlot,
                item.CreatedAt,
                Payment = item.Payment == null ? null : new
                {
                    item.Payment.PaymentId,
                    item.Payment.PaymentGateway,
                    item.Payment.PaymentStatus,
                    item.Payment.TransactionId,
                    item.Payment.PaidAt
                },
                Items = item.OrderItems.Select(orderItem => new
                {
                    orderItem.OrderItemId,
                    orderItem.ProductId,
                    orderItem.ProductName,
                    ImageUrl = orderItem.Product != null ? orderItem.Product.ImageUrl : null,
                    orderItem.Quantity,
                    orderItem.UnitPrice,
                    orderItem.Color,
                    orderItem.UpholsteryMaterial,
                    ItemTotal = orderItem.Quantity * orderItem.UnitPrice
                }).ToList()
            })
            .FirstOrDefaultAsync();

        if (order == null)
            return NotFound(new { message = "Order not found." });

        return Ok(order);
    }

    // DELETE /api/orders/{id}
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> CancelOrder(int id)
    {
        var userId = GetUserId();
        var order = await _db.Orders.FirstOrDefaultAsync(item => item.OrderId == id && item.UserId == userId);
        if (order == null)
            return NotFound(new { message = "Order not found." });
        if (order.OrderStatus != WaitingStatus)
            return BadRequest(new { message = "Only orders waiting for confirmation can be cancelled." });

        order.OrderStatus = CancelledStatus;
        await _db.SaveChangesAsync();
        return Ok(new { message = "Order cancelled successfully.", orderId = order.OrderId, orderStatus = order.OrderStatus });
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

public class UpdateOrderStatusRequest
{
    public string? OrderStatus { get; set; }
}
