using System.Net;
using System.Net.Mail;

namespace ServerFurniture.Services;

public class EmailService : IEmailService
{
    private readonly IConfiguration _config;
    private readonly ILogger<EmailService> _logger;

    public EmailService(IConfiguration config, ILogger<EmailService> logger)
    {
        _config = config;
        _logger = logger;
    }

    public async Task SendOtpEmailAsync(string toEmail, string otpCode)
    {
        var smtpServer = _config["EmailSettings:SmtpServer"] ?? "smtp.gmail.com";
        var port = int.Parse(_config["EmailSettings:SmtpPort"] ?? "587");
        var senderEmail = _config["EmailSettings:SenderEmail"] ?? "";
        var senderName = _config["EmailSettings:SenderName"] ?? "Furniture App Support";
        var appPassword = _config["EmailSettings:AppPassword"] ?? "";

        using var client = new SmtpClient(smtpServer, port)
        {
            Credentials = new NetworkCredential(senderEmail, appPassword.Replace(" ", "")),
            EnableSsl = true
        };

        var subject = "Mã xác thực đặt lại mật khẩu - Furniture App";
        var body = $@"
<div style=""font-family: Arial, sans-serif; line-height: 1.6; color: #333; max-width: 600px; margin: 0 auto; padding: 20px; border: 1px solid #e0e0e0; border-radius: 8px;"">
    <h2 style=""color: #2b78e4; text-align: center;"">Xác nhận đặt lại mật khẩu</h2>
    <p>Xin chào,</p>
    <p>Chúng tôi nhận được yêu cầu đặt lại mật khẩu cho tài khoản Furniture App của bạn.</p>
    <p>Mã xác thực (OTP) của bạn là:</p>
    <div style=""text-align: center; margin: 30px 0;"">
        <span style=""display: inline-block; font-size: 32px; font-weight: bold; letter-spacing: 6px; color: #ffffff; background-color: #2b78e4; padding: 12px 28px; border-radius: 6px;"">{otpCode}</span>
    </div>
    <p>Mã này có hiệu lực trong vòng <strong>5 phút</strong>. Vui lòng không cung cấp mã này cho bất kỳ ai.</p>
    <p>Nếu bạn không thực hiện yêu cầu này, vui lòng bỏ qua email.</p>
    <hr style=""border: none; border-top: 1px solid #eee; margin: 20px 0;"" />
    <p style=""font-size: 12px; color: #888; text-align: center;"">Furniture App &copy; {DateTime.UtcNow.Year}. All rights reserved.</p>
</div>";

        var mailMessage = new MailMessage
        {
            From = new MailAddress(senderEmail, senderName),
            Subject = subject,
            Body = body,
            IsBodyHtml = true
        };
        mailMessage.To.Add(toEmail);

        try
        {
            await client.SendMailAsync(mailMessage);
            _logger.LogInformation("Sent OTP email successfully to {Email}", toEmail);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send OTP email to {Email}", toEmail);
            throw;
        }
    }
}

