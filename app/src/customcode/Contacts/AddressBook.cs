namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class AddressBook
{

    public static Deal CallDeal(AppDatabase db, Contact contact) => DealContacts.ActiveDealOf(db, contact);

    public static bool CanCall(AppDatabase db, Contact contact)
        => contact != null && !string.IsNullOrWhiteSpace(contact.Phone) && CallDeal(db, contact) != null;

    public static string LooksAfter(AppDatabase db, Contact contact)
    {
        var owner = CallDeal(db, contact)?.Owner;
        return owner == null ? "" : (owner.Name ?? "").Trim();
    }
}
