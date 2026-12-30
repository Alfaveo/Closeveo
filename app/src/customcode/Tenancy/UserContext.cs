namespace Closeveo;

public sealed class UserContext : IBusinessContext
{
    public UserContext(BusinessUser user) { User = user; }

    public BusinessUser User { get; set; }
}
