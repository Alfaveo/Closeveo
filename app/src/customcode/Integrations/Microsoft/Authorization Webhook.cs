namespace Closeveo.Webhook;

    public record MicrosoftApiPayload(
        string QueryToken,
        bool IsAuthorization,
        List<GraphNotification> Notifications = null);

    public record GraphNotification(
        string ChangeType,
        string ResourceId);

    public record MicrosoftOAuthCallbackPayload(
        Guid UserId,
        string Code,
        string Error,
        string ErrorDescription);

    public record GoogleOAuthCallbackPayload(
        Guid UserId,
        string Code,
        string Error,
        string ErrorDescription);

    public record ZoomOAuthCallbackPayload(
        Guid UserId,
        string Code,
        string Error,
        string ErrorDescription);
