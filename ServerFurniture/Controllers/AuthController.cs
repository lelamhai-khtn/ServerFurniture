using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServerFurniture.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using ServerFurniture.Services;

namespace ServerFurniture.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly FurnitureContext _db;
    private readonly ITokenService _tokens;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IEmailService _emailService;
    private readonly IOtpService _otpService;

    public AuthController(
        FurnitureContext db,
        ITokenService tokens,
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        IEmailService emailService,
        IOtpService otpService)
    {
        _db = db;
        _tokens = tokens;
        _config = config;
        _httpClientFactory = httpClientFactory;
        _emailService = emailService;
        _otpService = otpService;
    }

    public record ForgotPasswordRequest(string Email);

    public record VerifyOtpRequest(string Email, string Otp);

    public record VerifyOtpResponse(string Message, string ResetToken);

    public record ResetPasswordRequest(string Email, string ResetToken, string NewPassword);

    public record LoginRequest(string Email, string Password);

    public record RegisterRequest(string FullName, string Email, string Password);

    public record UserDto(
        int UserId,
        string Email,
        string? FullName,
        string? Phone,
        int RoleId,
        string? Gender,
        string? Address,
        string? Avatar,
        DateTime CreatedAt);

    public record LoginResponse(string AccessToken, string RefreshToken, DateTime RefreshExpiresAt, UserDto User);

    public record TokenResponse(string AccessToken, string RefreshToken, DateTime RefreshExpiresAt);

    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest req)
    {
        var normalizedEmail = req.Email.ToLower();
        var existingUser = await _db.Users.FirstOrDefaultAsync(u => u.Email == normalizedEmail);
        if (existingUser != null)
            return BadRequest("Email already registered");

        var newUser = new User
        {
            Email = normalizedEmail,
            FullName = req.FullName,
            PasswordHash = PasswordHasher.Hash(req.Password),
            CreatedAt = DateTime.UtcNow,
            RoleId = 2  // Default role for regular users
        };

        _db.Users.Add(newUser);
        await _db.SaveChangesAsync();

        var access = _tokens.CreateAccessToken(newUser);
        var refresh = _tokens.CreateRefreshToken(newUser.UserId, TimeSpan.FromDays(int.Parse(_config["Jwt:RefreshTokenExpirationDays"] ?? "30")));

        _db.RefreshTokens.Add(refresh);
        await _db.SaveChangesAsync();

        var userDto = new UserDto(
            newUser.UserId,
            newUser.Email,
            newUser.FullName,
            newUser.Phone,
            newUser.RoleId,
            newUser.Gender,
            newUser.Address,
            newUser.Avatar,
            newUser.CreatedAt ?? DateTime.UtcNow);

        return Ok(new LoginResponse(access, refresh.Token, refresh.ExpiresAt, userDto));
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest req)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == req.Email.ToLower());
        if (user == null || !PasswordHasher.Verify(req.Password, user.PasswordHash))
            return Unauthorized("Invalid email or password");

        var access = _tokens.CreateAccessToken(user);
        var refresh = _tokens.CreateRefreshToken(user.UserId, TimeSpan.FromDays(int.Parse(_config["Jwt:RefreshTokenExpirationDays"] ?? "30")));

        _db.RefreshTokens.Add(refresh);
        await _db.SaveChangesAsync();

        var userDto = new UserDto(
            user.UserId,
            user.Email,
            user.FullName,
            user.Phone,
            user.RoleId,
            user.Gender,
            user.Address,
            user.Avatar,
            user.CreatedAt ?? DateTime.UtcNow);

        return Ok(new LoginResponse(access, refresh.Token, refresh.ExpiresAt, userDto));
    }

    public record GoogleLoginRequest(string IdToken);

    [HttpPost("google")]
    public async Task<IActionResult> GoogleSignIn([FromBody] GoogleLoginRequest req)
    {
        // Verify token with Google
        var client = _httpClientFactory.CreateClient();
        var verifyUrl = $"https://oauth2.googleapis.com/tokeninfo?id_token={req.IdToken}";
        var res = await client.GetAsync(verifyUrl);
        if (!res.IsSuccessStatusCode) return Unauthorized("Invalid Google token");

        var payload = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var email = payload.RootElement.GetProperty("email").GetString();
        var sub = payload.RootElement.GetProperty("sub").GetString();
        var name = payload.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
        var picture = payload.RootElement.TryGetProperty("picture", out var p) ? p.GetString() : null;

        if (email == null || sub == null) return Unauthorized("Invalid Google token payload");

        var user = await _db.Users.FirstOrDefaultAsync(u => u.GoogleId == sub);

        if (user == null)
        {
            // Check if user exists by email but not linked to Google
            user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email);
            if (user != null)
            {
                // Link Google account to existing email
                user.GoogleId = sub;
                user.Avatar = picture ?? user.Avatar;
                _db.Users.Update(user);
            }
            else
            {
                // Create new user from Google
                user = new User
                {
                    Email = email,
                    GoogleId = sub,
                    FullName = name ?? email,
                    Avatar = picture,
                    CreatedAt = DateTime.UtcNow,
                    RoleId = 2  // Default role for regular users
                };
                _db.Users.Add(user);
            }
            await _db.SaveChangesAsync();
        }
        else
        {
            // User already linked, just update avatar if changed
            if (!string.IsNullOrEmpty(picture) && user.Avatar != picture)
            {
                user.Avatar = picture;
                _db.Users.Update(user);
                await _db.SaveChangesAsync();
            }
        }

        var access = _tokens.CreateAccessToken(user);
        var refresh = _tokens.CreateRefreshToken(user.UserId, TimeSpan.FromDays(int.Parse(_config["Jwt:RefreshTokenExpirationDays"] ?? "30")));
        _db.RefreshTokens.Add(refresh);
        await _db.SaveChangesAsync();

        var userDto = new UserDto(
            user.UserId,
            user.Email,
            user.FullName,
            user.Phone,
            user.RoleId,
            user.Gender,
            user.Address,
            user.Avatar,
            user.CreatedAt ?? DateTime.UtcNow);

        return Ok(new LoginResponse(access, refresh.Token, refresh.ExpiresAt, userDto));
    }

    public record RefreshRequest(string RefreshToken);

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest req)
    {
        var existing = await _db.RefreshTokens.Include(r => r.User).FirstOrDefaultAsync(r => r.Token == req.RefreshToken);
        if (existing == null || existing.Revoked || existing.ExpiresAt < DateTime.UtcNow)
            return Unauthorized("Invalid refresh token");

        // revoke existing and issue new refresh token
        existing.Revoked = true;
        var newRefresh = _tokens.CreateRefreshToken(existing.UserId, TimeSpan.FromDays(int.Parse(_config["Jwt:RefreshTokenExpirationDays"] ?? "30")));

        _db.RefreshTokens.Add(newRefresh);
        await _db.SaveChangesAsync();

        var access = _tokens.CreateAccessToken(existing.User!);
        return Ok(new TokenResponse(access, newRefresh.Token, newRefresh.ExpiresAt));
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        var userIdValue = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        if (!int.TryParse(userIdValue, out var userId))
            return Unauthorized(new { message = "User token không hợp lệ" });

        var refreshTokens = await _db.RefreshTokens
            .Where(r => r.UserId == userId && !r.Revoked)
            .ToListAsync();

        foreach (var refreshToken in refreshTokens)
            refreshToken.Revoked = true;

        await _db.SaveChangesAsync();

        return Ok(new { message = "Đăng xuất thành công khỏi tất cả phiên" });
    }

    [HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Email))
            return BadRequest(new { message = "Email không được để trống" });

        var normalizedEmail = req.Email.Trim().ToLower();
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == normalizedEmail);

        if (user == null)
        {
            return NotFound(new { message = "Email không tồn tại trong hệ thống" });
        }

        // Tạo mã OTP 6 số ngẫu nhiên có hiệu lực 5 phút
        var otp = _otpService.GenerateOtp(normalizedEmail, TimeSpan.FromMinutes(5));

        try
        {
            await _emailService.SendOtpEmailAsync(normalizedEmail, otp);
            return Ok(new { message = "Mã xác thực OTP đã được gửi đến email của bạn" });
        }
        catch (Exception)
        {
            return StatusCode(500, new { message = "Không thể gửi email lúc này. Vui lòng thử lại sau." });
        }
    }

    [HttpPost("verify-otp")]
    public IActionResult VerifyOtp([FromBody] VerifyOtpRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Otp))
            return BadRequest(new { message = "Email và mã OTP không được để trống" });

        var normalizedEmail = req.Email.Trim().ToLower();
        var isValid = _otpService.VerifyOtp(normalizedEmail, req.Otp.Trim(), out var resetToken);

        if (!isValid)
        {
            return BadRequest(new { message = "Mã xác thực không hợp lệ hoặc đã hết hạn" });
        }

        return Ok(new VerifyOtpResponse("Xác thực thành công", resetToken!));
    }

    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.ResetToken) || string.IsNullOrWhiteSpace(req.NewPassword))
            return BadRequest(new { message = "Dữ liệu yêu cầu không đầy đủ" });

        if (req.NewPassword.Length < 6)
            return BadRequest(new { message = "Mật khẩu mới phải có ít nhất 6 ký tự" });

        var normalizedEmail = req.Email.Trim().ToLower();
        var isValidToken = _otpService.ValidateResetToken(normalizedEmail, req.ResetToken);

        if (!isValidToken)
        {
            return BadRequest(new { message = "Phiên đặt lại mật khẩu không hợp lệ hoặc đã hết hạn" });
        }

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == normalizedEmail);
        if (user == null)
        {
            return NotFound(new { message = "Tài khoản không tồn tại" });
        }

        // Cập nhật mật khẩu mới đã hash
        user.PasswordHash = PasswordHasher.Hash(req.NewPassword);
        _db.Users.Update(user);

        // Thu hồi toàn bộ refresh tokens cũ để bắt đăng nhập lại
        var refreshTokens = await _db.RefreshTokens.Where(r => r.UserId == user.UserId && !r.Revoked).ToListAsync();
        foreach (var rf in refreshTokens)
        {
            rf.Revoked = true;
        }

        await _db.SaveChangesAsync();

        // Xóa phiên OTP
        _otpService.Invalidate(normalizedEmail);

        return Ok(new { message = "Đặt lại mật khẩu thành công. Vui lòng đăng nhập với mật khẩu mới." });
    }
}
