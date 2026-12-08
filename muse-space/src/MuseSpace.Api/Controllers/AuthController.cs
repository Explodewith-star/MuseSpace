using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using BCrypt.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MuseSpace.Contracts.Auth;
using MuseSpace.Contracts.Common;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController(
    MuseSpaceDbContext db,
    IConfiguration configuration) : ControllerBase
{
    // ── 普通用户登录（白名单手机号） ──────────────────────────────────────────
    [HttpPost("login")]
    public async Task<ActionResult<ApiResponse<LoginResponse>>> Login(
        [FromBody] LoginRequest request,
        CancellationToken ct)
    {
        var phone = request.PhoneNumber?.Trim();
        if (string.IsNullOrEmpty(phone))
            return BadRequest(ApiResponse<LoginResponse>.Fail("手机号不能为空"));

        var user = await db.Users.FirstOrDefaultAsync(u => u.PhoneNumber == phone, ct);
        if (user?.Role == "Admin" || IsConfiguredAdmin(phone))
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse<LoginResponse>.Fail("管理员账号需要密码"));

        if (user is null)
            return Unauthorized(ApiResponse<LoginResponse>.Fail("手机号未授权，请联系管理员添加"));

        user.LastLoginAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var expiryDays = configuration.GetValue<int>("Auth:UserTokenExpiryDays", 7);
        var expiresAt = DateTime.UtcNow.AddDays(expiryDays);
        var token = GenerateJwt(user.Id, user.PhoneNumber, user.Role, expiresAt);

        return Ok(ApiResponse<LoginResponse>.Ok(new LoginResponse
        {
            Token = token,
            Role = user.Role,
            UserId = user.Id,
            PhoneNumber = user.PhoneNumber,
            ExpiresAt = expiresAt
        }));
    }

    // ── 管理员登录（手机号 + 密码） ───────────────────────────────────────────
    [HttpPost("admin-login")]
    public async Task<ActionResult<ApiResponse<LoginResponse>>> AdminLogin(
        [FromBody] AdminLoginRequest request,
        CancellationToken ct)
    {
        var phone = request.PhoneNumber?.Trim();
        var password = request.Password;

        if (string.IsNullOrEmpty(phone) || string.IsNullOrEmpty(password))
            return BadRequest(ApiResponse<LoginResponse>.Fail("手机号和密码不能为空"));

        var admin = await db.Users.FirstOrDefaultAsync(u => u.PhoneNumber == phone, ct);
        if (admin?.PasswordHash is null && IsConfiguredAdmin(phone))
            admin = await MigrateConfiguredAdminAsync(admin, phone, password, ct);

        if (admin is null || admin.Role != "Admin" || !VerifyPassword(password, admin.PasswordHash))
            return Unauthorized(ApiResponse<LoginResponse>.Fail("手机号或密码错误"));

        admin.LastLoginAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var expiryHours = configuration.GetValue<int>("Auth:AdminTokenExpiryHours", 24);
        var expiresAt = DateTime.UtcNow.AddHours(expiryHours);
        var token = GenerateJwt(admin.Id, admin.PhoneNumber, "Admin", expiresAt);

        return Ok(ApiResponse<LoginResponse>.Ok(new LoginResponse
        {
            Token = token,
            Role = "Admin",
            UserId = admin.Id,
            PhoneNumber = admin.PhoneNumber,
            ExpiresAt = expiresAt
        }));
    }

    // 查询手机号是否匹配待迁移的管理员配置。
    private bool IsConfiguredAdmin(string phone) => phone == configuration["Admin:PhoneNumber"]?.Trim();

    // 在旧密码通过校验后保存哈希，已有数据库哈希由条件更新保护。
    private async Task<User?> MigrateConfiguredAdminAsync(User? admin, string phone, string password, CancellationToken ct)
    {
        var legacyHash = configuration["Admin:PasswordHash"];
        if (!VerifyPassword(password, legacyHash))
            return null;

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO users ("Id", "PhoneNumber", "Role", "PasswordHash", "CreatedAt")
            VALUES ({Guid.NewGuid()}, {phone}, 'Admin', {legacyHash}, {DateTime.UtcNow})
            ON CONFLICT ("PhoneNumber") DO UPDATE
            SET "Role" = EXCLUDED."Role", "PasswordHash" = EXCLUDED."PasswordHash"
            WHERE users."PasswordHash" IS NULL
            """, ct);

        if (admin is null)
            return await db.Users.FirstOrDefaultAsync(u => u.PhoneNumber == phone, ct);

        await db.Entry(admin).ReloadAsync(ct);
        return admin;
    }

    // 校验 BCrypt 密码，配置缺失或哈希损坏时拒绝登录。
    private static bool VerifyPassword(string password, string? hash)
    {
        if (hash is not { Length: 60 } || !hash.StartsWith("$2", StringComparison.Ordinal))
            return false;

        try
        {
            return BCrypt.Net.BCrypt.Verify(password, hash);
        }
        catch (Exception ex) when (ex is SaltParseException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    // ── 验证当前 Token ────────────────────────────────────────────────────────
    [HttpGet("me")]
    public ActionResult<ApiResponse<UserResponse>> Me()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var phone = User.FindFirstValue(ClaimTypes.MobilePhone);
        var role = User.FindFirstValue(ClaimTypes.Role);

        if (userId is null)
            return Unauthorized(ApiResponse<UserResponse>.Fail("未登录"));

        return Ok(ApiResponse<UserResponse>.Ok(new UserResponse
        {
            Id = Guid.Parse(userId),
            PhoneNumber = phone ?? "",
            Role = role ?? "User"
        }));
    }

    private string GenerateJwt(Guid userId, string phone, string role, DateTime expiresAt)
    {
        var secret = configuration["Auth:JwtSecret"]
            ?? throw new InvalidOperationException("Auth:JwtSecret 未配置");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.MobilePhone, phone),
            new Claim(ClaimTypes.Role, role),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        };

        var token = new JwtSecurityToken(
            claims: claims,
            expires: expiresAt,
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
