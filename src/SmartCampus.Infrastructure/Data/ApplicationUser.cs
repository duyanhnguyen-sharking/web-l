using Microsoft.AspNetCore.Identity;

namespace SmartCampus.Infrastructure.Data;

public class ApplicationUser : IdentityUser
{
    public string FullName { get; set; } = string.Empty;
    public string? Department { get; set; }
    public bool IsActive { get; set; } = true;
    public string? TotpSecretEncrypted { get; set; }
    public string? RecoveryCodesHashJson { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

