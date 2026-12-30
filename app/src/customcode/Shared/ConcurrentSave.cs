namespace Closeveo;

using System;

public static class ConcurrentSave
{

    public const int MaxAttempts = 3;

    private const int RetryDelayMs = 40;

    public static bool IsConcurrencyConflict(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e.GetType().Name.IndexOf("DirtyWrite", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    public static bool Run(AppDatabase db, Action reload, Func<bool> apply, string what)
    {
        if (db == null || apply == null)
            return false;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                if (attempt > 1)
                {
                    reload?.Invoke();
                    System.Threading.Thread.Sleep(RetryDelayMs);
                }

                if (!apply())
                    return true;

                db.SaveChangesWithoutEventPropagation();

                if (attempt > 1)
                    App.Log.Info($"ConcurrentSave: {what} saved on attempt {attempt} — another command had changed the row in the meantime.");

                return true;
            }
            catch (Exception ex) when (IsConcurrencyConflict(ex) && attempt < MaxAttempts)
            {

                App.Log.Debug($"ConcurrentSave: {what} lost a race on attempt {attempt}, re-reading and applying again.");
            }
            catch (Exception ex)
            {

                App.Log.Warning($"ConcurrentSave: {what} failed ({ex.Message}). The value stays pending for the next save.");
                return false;
            }
        }

        App.Log.Warning($"ConcurrentSave: {what} gave up after {MaxAttempts} attempts — another command keeps winning the race.");
        return false;
    }
}
