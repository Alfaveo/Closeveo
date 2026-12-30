namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

internal static class KnownVisitor
{
    internal sealed class Person
    {
        public string Name = "";
        public string Phone = "";
        public string Company = "";
    }

    internal const int MaxAddressesPerHour = 30;

    private static readonly object Gate = new object();
    private static readonly Dictionary<Guid, Dictionary<string, DateTime>> Asked = new Dictionary<Guid, Dictionary<string, DateTime>>();

    internal static bool Asks(AppDatabase db, string meeting, string slug, string type, string email, string field)
    {
        if (!PublicBooking.IsValidEmail(email)) return true;
        try
        {
            var person = Find(db, PublicBooking.Resolve(db, slug, type, meeting)?.Tenant, email);
            return string.IsNullOrWhiteSpace(field switch
            {
                "name" => person.Name,
                "phone" => person.Phone,
                "company" => person.Company,
                _ => "",
            });
        }
        catch (Exception ex)
        {
            App.Log.Error($"Public booking: looking up what is known about a visitor failed: {ex}");
            return true;
        }
    }

    internal static Person Find(AppDatabase db, Tenant tenant, string email)
    {
        if (tenant == null || !PublicBooking.IsValidEmail(email)) return new Person();
        if (!MayLookUp(tenant.Id, email, DateTime.UtcNow))
        {
            App.Log.Warning($"Public booking: more than {MaxAddressesPerHour} e-mail addresses in an hour at '{tenant.Code}' - the form asks for everything.");
            return new Person();
        }
        return Read(db, tenant, email);
    }

    internal static Person Read(AppDatabase db, Tenant tenant, string email)
    {
        using (TenantRun.Enter(tenant))
        {

            var contact = InquiryUtils.FindContactByEmail(db, email);
            var name = $"{contact?.Name} {contact?.Surname}".Trim();
            return new Person
            {

                Name = name.Contains('@') || !name.Any(char.IsLetter) ? "" : name,
                Phone = (contact?.Phone ?? "").Trim(),
                Company = (contact?.Company?.Name ?? "").Trim(),
            };
        }
    }

    internal static bool MayLookUp(Guid tenantId, string email, DateTime nowUtc)
    {
        var address = email.Trim().ToLowerInvariant();
        lock (Gate)
        {
            if (!Asked.TryGetValue(tenantId, out var addresses))
                Asked[tenantId] = addresses = new Dictionary<string, DateTime>();
            var old = new List<string>();
            foreach (var pair in addresses)
                if (pair.Value <= nowUtc.AddHours(-1)) old.Add(pair.Key);
            foreach (var key in old) addresses.Remove(key);
            if (!addresses.ContainsKey(address))
            {
                if (addresses.Count >= MaxAddressesPerHour) return false;
                addresses[address] = nowUtc;
            }
            return true;
        }
    }
}
