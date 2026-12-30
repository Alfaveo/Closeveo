namespace Closeveo;

using System;
using System.Threading;

public static class AmbientUser
{
    private static readonly AsyncLocal<BusinessUser> current = new AsyncLocal<BusinessUser>();

    public static BusinessUser Current => current.Value;

    public static void Remember(IBusinessContext ctx)
    {
        if (ctx?.User != null)
            current.Value = ctx.User;
    }

    public static IDisposable Enter(BusinessUser user)
    {
        var previous = current.Value;
        current.Value = user;
        return new Restore(previous);
    }

    private sealed class Restore : IDisposable
    {
        private readonly BusinessUser previous;
        public Restore(BusinessUser previous) { this.previous = previous; }
        public void Dispose() => current.Value = previous;
    }
}
