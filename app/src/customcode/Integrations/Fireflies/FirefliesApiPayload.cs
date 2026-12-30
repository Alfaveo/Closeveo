namespace Closeveo;

public record FirefliesApiPayload(string Token, System.Guid? TenantId = null) : ITenantPayload;
