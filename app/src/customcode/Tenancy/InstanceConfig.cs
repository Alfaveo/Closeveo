namespace Closeveo;

using System;
using System.Collections.Generic;

public static class InstanceConfig
{

    public static string SecretsKeyOverride;

    private static App.___Nested_Features.___Nested_Tenancy.___Nested_Config Tenancy => App.Features.Tenancy.Config;

    public static string OperatorTenantCode => (Safe(() => Tenancy.OperatorTenant) ?? "").Trim().ToUpperInvariant();

    public static string SecretsKey => SecretsKeyOverride ?? Safe(() => Tenancy.SecretsKey) ?? "";
    public static string SecretsKeyPrevious => Safe(() => Tenancy.SecretsKeyPrevious) ?? "";

    public static (bool Enabled, string Server, int Port, string Login, string Password, string Email, string DisplayName) Emails()
    {
        var f = App.Features.Emails;
        return (f.IsEnabled, f.Config.SMTPServer, (int)f.Config.SMTPPort, f.Config.SMTPLogin, f.Config.SMTPPassword, f.Config.SMTPEmail, f.Config.DisplayName);
    }

    private static T Safe<T>(Func<T> read)
    {
        try { return read(); } catch (Exception) { return default; }
    }
}
