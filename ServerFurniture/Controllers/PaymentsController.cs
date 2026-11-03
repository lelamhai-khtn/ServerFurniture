using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServerFurniture.Data;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ServerFurniture.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PaymentsController : ControllerBase
{
    private readonly FurnitureContext _db;
    private readonly IConfiguration _config;
    private readonly ILogger<PaymentsController> _logger;

    public PaymentsController(FurnitureContext db, IConfiguration config, ILogger<PaymentsController> logger)
    {
        _db = db;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// API hứng Webhook từ SePay khi có biến động số dư (khách chuyển khoản thành công)
    /// URL: POST /api/payments/sepay-webhook
    /// </summary>
    [HttpPost("sepay-webhook")]
    [AllowAnonymous] // SePay gọi từ Internet vào, không cần đăng nhập JWT
    public async Task<IActionResult> HandleSepayWebhook([FromBody] SepayWebhookPayload payload)
    {
        if (payload == null)
        {
            return BadRequest(new { success = false, message = "Dữ liệu webhook rỗng" });
        }

        _logger.LogInformation("Nhận webhook SePay: ID {Id}, Số tiền: {Amount}, Nội dung: {Content}",
            payload.Id, payload.TransferAmount, payload.Content);

        // 1. Kiểm tra API Key / Secret của SePay (nếu cấu hình)
        var configuredApiKey = _config["Sepay:ApiKey"];
        if (!string.IsNullOrWhiteSpace(configuredApiKey))
        {
            var authHeader = Request.Headers["Authorization"].ToString();
            if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.Contains(configuredApiKey))
            {
                _logger.LogWarning("SePay Webhook: API Key không hợp lệ.");
                return Unauthorized(new { success = false, message = "API Key không hợp lệ" });
            }
        }

        // 2. Chỉ xử lý giao dịch TIỀN VÀO (transferType == "in")
        if (!string.Equals(payload.TransferType, "in", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { success = true, message = "Bỏ qua vì không phải giao dịch tiền vào" });
        }

        // 3. Trích xuất mã đơn hàng từ nội dung chuyển khoản (hỗ trợ DH15, SEPAY15, ORDER15...)
        int? orderId = ExtractOrderId(payload.Content);
        if (!orderId.HasValue)
        {
            _logger.LogWarning("Không thể bóc tách OrderId từ nội dung: {Content}", payload.Content);
            return Ok(new { success = false, message = "Không tìm thấy mã đơn hàng trong nội dung chuyển khoản" });
        }

        // 4. Tìm đơn hàng trong cơ sở dữ liệu
        var order = await _db.Orders
            .Include(o => o.Payment)
            .FirstOrDefaultAsync(o => o.OrderId == orderId.Value);

        if (order == null)
        {
            _logger.LogWarning("Không tìm thấy đơn hàng với OrderId: {OrderId}", orderId);
            return Ok(new { success = false, message = $"Không tìm thấy đơn hàng #{orderId}" });
        }

        // 5. Kiểm tra nếu đơn hàng đã được thanh toán trước đó
        if (order.Payment != null && order.Payment.PaymentStatus == "Đã thanh toán")
        {
            return Ok(new { success = true, message = "Đơn hàng đã được thanh toán trước đó" });
        }

        // 6. Kiểm tra số tiền chuyển khoản có đủ với tổng tiền đơn hàng hay không (tránh gian lận chuyển thiếu)
        // Cho phép dung sai nhỏ (nếu có làm tròn)
        if (payload.TransferAmount < order.TotalAmount)
        {
            _logger.LogWarning("Đơn hàng #{OrderId} thiếu tiền: Cần {Required}, thực nhận {Actual}",
                order.OrderId, order.TotalAmount, payload.TransferAmount);
            // Vẫn lưu log nhưng ghi chú trạng thái thanh toán thiếu
            if (order.Payment != null)
            {
                order.Payment.PaymentStatus = "Thanh toán thiếu";
                order.Payment.TransactionId = payload.ReferenceCode ?? payload.Id.ToString();
                order.Payment.WebhookRawData = JsonSerializer.Serialize(payload);
                await _db.SaveChangesAsync();
            }
            return Ok(new { success = false, message = $"Số tiền chuyển ({payload.TransferAmount}) không đủ tổng tiền đơn hàng ({order.TotalAmount})" });
        }

        try
        {
            // 7. Cập nhật trạng thái đơn hàng và bảng Payment
            order.OrderStatus = "Đã thanh toán";

            if (order.Payment == null)
            {
                order.Payment = new Payment
                {
                    OrderId = order.OrderId,
                    PaymentGateway = "Sepay"
                };
                _db.Payments.Add(order.Payment);
            }

            order.Payment.PaymentStatus = "Đã thanh toán";
            order.Payment.TransactionId = payload.ReferenceCode ?? payload.Id.ToString();
            order.Payment.PaidAt = DateTime.UtcNow;
            // Lưu toàn bộ dữ liệu giao dịch gốc do SePay gửi sang để tra cứu chi tiết sau này
            order.Payment.WebhookRawData = JsonSerializer.Serialize(payload);

            await _db.SaveChangesAsync();

            _logger.LogInformation("Cập nhật đơn hàng #{OrderId} thành công qua SePay", order.OrderId);

            return Ok(new
            {
                success = true,
                message = $"Đã cập nhật đơn hàng #{order.OrderId} thành công"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi cập nhật đơn hàng qua SePay Webhook");
            return StatusCode(500, new { success = false, message = "Lỗi xử lý server", error = ex.Message });
        }
    }

    /// <summary>
    /// API cho phép Tra cứu lịch sử thanh toán của một đơn hàng
    /// URL: GET /api/payments/order/{orderId}
    /// Dùng cho cả Admin và Khách hàng kiểm tra tình trạng tiền về, chi tiết giao dịch ngân hàng
    /// </summary>
    [HttpGet("order/{orderId:int}")]
    [Authorize]
    public async Task<IActionResult> GetPaymentByOrderId(int orderId)
    {
        var order = await _db.Orders
            .Include(o => o.Payment)
            .Include(o => o.User)
            .FirstOrDefaultAsync(o => o.OrderId == orderId);

        if (order == null)
        {
            return NotFound(new { message = "Không tìm thấy đơn hàng" });
        }

        var payment = order.Payment;
        if (payment == null)
        {
            return Ok(new
            {
                orderId = order.OrderId,
                orderStatus = order.OrderStatus,
                totalAmount = order.TotalAmount,
                paymentStatus = "Chưa có thông tin thanh toán"
            });
        }

        // Parse ngược lại dữ liệu gốc của SePay từ WebhookRawData để hiển thị chi tiết tra cứu
        SepayWebhookPayload? rawSepay = null;
        if (!string.IsNullOrWhiteSpace(payment.WebhookRawData))
        {
            try
            {
                rawSepay = JsonSerializer.Deserialize<SepayWebhookPayload>(payment.WebhookRawData);
            }
            catch { }
        }

        return Ok(new
        {
            orderId = order.OrderId,
            customerName = order.User?.FullName,
            orderStatus = order.OrderStatus,
            totalAmount = order.TotalAmount,
            payment = new
            {
                paymentId = payment.PaymentId,
                paymentGateway = payment.PaymentGateway,
                paymentStatus = payment.PaymentStatus,
                transactionId = payment.TransactionId,
                paidAt = payment.PaidAt,
                // Thông tin chi tiết bóc tách từ giao dịch ngân hàng (nếu là SePay)
                bankDetails = rawSepay != null ? new
                {
                    sepayTransactionId = rawSepay.Id,
                    bank = rawSepay.Gateway,
                    receiverAccount = rawSepay.AccountNumber,
                    amountReceived = rawSepay.TransferAmount,
                    transferContent = rawSepay.Content,
                    transactionDate = rawSepay.TransactionDate
                } : null
            }
        });
    }

    /// <summary>
    /// Hàm bóc tách OrderId từ nội dung chuyển khoản
    /// Hỗ trợ: DH15, SEPAY15, ORDER15 hoặc số 15
    /// </summary>
    private static int? ExtractOrderId(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;

        var prefixMatch = Regex.Match(content, @"(?:DH|SEPAY|SE|ORDER)\s*([0-9]+)", RegexOptions.IgnoreCase);
        if (prefixMatch.Success && int.TryParse(prefixMatch.Groups[1].Value, out int idWithPrefix))
        {
            return idWithPrefix;
        }

        var numberMatch = Regex.Match(content, @"\b([0-9]+)\b");
        if (numberMatch.Success && int.TryParse(numberMatch.Groups[1].Value, out int id))
        {
            return id;
        }

        return null;
    }
}

/// <summary>
/// Cấu trúc dữ liệu JSON do SePay gửi sang qua Webhook
/// </summary>
public class SepayWebhookPayload
{
    public long Id { get; set; }                           // ID giao dịch trên SePay
    public string? Gateway { get; set; }                   // Tên ngân hàng nhận (MBBank, VCB...)
    public string? TransactionDate { get; set; }           // Ngày giờ giao dịch từ ngân hàng
    public string? AccountNumber { get; set; }             // Số tài khoản nhận tiền
    public string? SubAccount { get; set; }
    public string? Code { get; set; }
    public string? Content { get; set; }                   // Nội dung chuyển khoản thực tế
    public string? TransferType { get; set; }              // "in" (tiền vào)
    public string? Description { get; set; }
    public decimal TransferAmount { get; set; }            // Số tiền thực nhận
    public string? ReferenceCode { get; set; }             // Mã tham chiếu ngân hàng
    public decimal Accumulated { get; set; }               // Số dư tích lũy
}
