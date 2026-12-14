namespace SmartCampus.Core.Security;

public static class AppRoles
{
    public const string Admin = "Admin";
    public const string QTM = "QTM";
    public const string LanhDao = "LanhDao";

    public static readonly string[] All = [Admin, QTM, LanhDao];

    public static string GetDisplayName(string role) => role switch
    {
        Admin => "Admin hệ thống",
        QTM => "Quản trị mạng (QTM)",
        LanhDao => "Lãnh đạo",
        _ => role
    };
}

public static class AppPolicies
{
    public const string Viewer = "RequireViewer";
    public const string Operator = "RequireOperator";
    public const string Administrator = "RequireAdmin";
}

