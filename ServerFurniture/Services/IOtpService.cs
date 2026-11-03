using System.Collections.Concurrent;

namespace ServerFurniture.Services;

public class OtpRecord
{
    public string OtpCode { get; set; } = null!;
    public DateTime ExpiryTime { get; set; }
    public int AttemptCount { get; set; }
    public string? ResetToken { get; set; }
    public DateTime? ResetTokenExpiryTime { get; set; }
}

public interface IOtpService
{
    string GenerateOtp(string email, TimeSpan lifetime);
    bool VerifyOtp(string email, string otpCode, out string? resetToken);
    bool ValidateResetToken(string email, string resetToken);
    void Invalidate(string email);
}

public class OtpService : IOtpService
{
    private readonly ConcurrentDictionary<string, OtpRecord> _storage = new(StringComparer.OrdinalIgnoreCase);

    public string GenerateOtp(string email, TimeSpan lifetime)
    {
        var random = new Random();
        var otp = random.Next(100000, 999999).ToString();

        var record = new OtpRecord
        {
            OtpCode = otp,
            ExpiryTime = DateTime.UtcNow.Add(lifetime),
            AttemptCount = 0
        };

        _storage[email] = record;
        return otp;
    }

    public bool VerifyOtp(string email, string otpCode, out string? resetToken)
    {
        resetToken = null;
        if (!_storage.TryGetValue(email, out var record))
        {
            return false;
        }

        if (record.ExpiryTime < DateTime.UtcNow)
        {
            _storage.TryRemove(email, out _);
            return false;
        }

        record.AttemptCount++;
        if (record.AttemptCount > 5)
        {
            _storage.TryRemove(email, out _);
            return false;
        }

        if (record.OtpCode != otpCode)
        {
            return false;
        }

        // Hợp lệ -> tạo resetToken tạm thời có hạn 10 phút để người dùng đổi mật khẩu
        resetToken = Guid.NewGuid().ToString("N");
        record.ResetToken = resetToken;
        record.ResetTokenExpiryTime = DateTime.UtcNow.AddMinutes(10);
        // Huỷ mã OTP để không dùng lại được
        record.OtpCode = string.Empty;

        return true;
    }

    public bool ValidateResetToken(string email, string resetToken)
    {
        if (string.IsNullOrWhiteSpace(resetToken))
            return false;

        if (!_storage.TryGetValue(email, out var record))
            return false;

        if (record.ResetTokenExpiryTime == null || record.ResetTokenExpiryTime < DateTime.UtcNow)
        {
            _storage.TryRemove(email, out _);
            return false;
        }

        return record.ResetToken == resetToken;
    }

    public void Invalidate(string email)
    {
        _storage.TryRemove(email, out _);
    }
}

