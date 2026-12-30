namespace Closeveo;

using System;
using System.Linq;

public static class AiLogRetention
{

    public const int RetentionDays = 30;

    public const int BatchSize = 500;

    public const int MaxBatchesPerRun = 20;
    public static readonly TimeSpan MaxRunTime = TimeSpan.FromMinutes(2);

    public static string Run(AppDatabase db)
    {
        if (db == null)
            return "AiLogRetention: no database";

        var cutoff = DateTime.Now.AddDays(-RetentionDays);
        var started = DateTime.Now;
        var deleted = 0;

        for (var round = 0; round < MaxBatchesPerRun && DateTime.Now - started < MaxRunTime; round++)
        {
            var batch = db.AILogSet
                .Where(x => x.DateCreated < cutoff)
                .OrderBy(x => x.DateCreated)
                .Take(BatchSize)
                .ToList();
            if (batch.Count == 0)
                break;

            foreach (var row in batch)
                db.AILogSet.Delete(row);

            db.SaveChangesWithoutEventPropagation();
            deleted += batch.Count;
        }

        var note = $"AiLogRetention: deleted {deleted} AILog rows older than {RetentionDays} days (before {cutoff:yyyy-MM-dd HH:mm}).";
        App.Log.Info(note);
        return note;
    }
}
