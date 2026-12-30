namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

public static class InquiryImportJobRunner
{

    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan MissingSourceGracePeriod = TimeSpan.FromSeconds(30);

    private static readonly DateTime ProcessStartedAt = DateTime.Now;
    private static readonly Dictionary<Guid, object> GateByTenant = new Dictionary<Guid, object>();

    private static readonly TimeSpan GateWait = TimeSpan.FromSeconds(3);

    public static bool IsStaleRunning(DateTime? startedAt, DateTime now, DateTime? processStartedAt = null)
    {
        if (!startedAt.HasValue)
            return true;
        if (now - startedAt.Value >= StaleAfter)
            return true;
        if (processStartedAt.HasValue && startedAt.Value < processStartedAt.Value)
            return true;
        return false;
    }

    public static bool CanStart(string statusCode, DateTime? startedAt, DateTime now, DateTime? processStartedAt = null)
    {
        if (string.Equals(statusCode, "PENDING", StringComparison.Ordinal))
            return true;
        if (string.Equals(statusCode, "RUNNING", StringComparison.Ordinal))
            return IsStaleRunning(startedAt, now, processStartedAt);
        return false;
    }

    public static string DescribeSubtitle(InquiryImportJob job)
    {
        if (job == null)
            return "";
        var status = job.Status?.Name ?? "";
        var progress = $"{job.ProcessedRows} / {job.TotalRows}";
        return string.IsNullOrEmpty(status) ? progress : $"{status} ({progress})";
    }

    public static InquiryImportJob Enqueue(
        AppDatabase db,
        IBusinessContext ctx,
        InquirySource setting,
        string fileName,
        byte[] csvBytes,
        int totalRows)
    {
        if (db == null) throw new ArgumentNullException(nameof(db));
        if (setting == null) throw new ArgumentNullException(nameof(setting));
        if (csvBytes == null || csvBytes.Length == 0) throw new ArgumentException("CSV content is empty.", nameof(csvBytes));

        var effectiveFileName = string.IsNullOrWhiteSpace(fileName) ? "inquiries.csv" : fileName.Trim();
        var currentUser = UserUtils.CurrentAppUser(db, ctx?.User);

        var job = db.InquiryImportJobSet.Add(new InquiryImportJob
        {
            Name = InquiryImportUtils.BuildJobName(effectiveFileName, setting.Name, DateTime.Now),
            Status = InquiryImportJobStatus.PENDING,
            InquirySource = setting,
            Owner = currentUser,
            Tenant = setting.Tenant,
            TotalRows = totalRows,
            ProcessedRows = 0,
            CreatedCount = 0,
            DuplicateCount = 0,
            InvalidCount = 0,
            ErrorCount = 0,
            LastError = "",
        });

        db.SaveChangesWithoutEventPropagation();

        var jobId = job.Id;
        if (job.SourceCsv == null)
            job = db.InquiryImportJobSet.FirstOrDefault(j => j.Id == jobId) ?? job;

        job.SourceCsv.AddRevision(effectiveFileName, csvBytes);

        db.SaveChanges();

        App.Log.Info($"InquiryImportJobRunner: queued job '{job.Name}' ({job.Id}) with {totalRows} row(s).");
        return job;
    }

    public static bool TryRunAtOnce(Tenant tenant, Action import)
    {
        var gate = GateFor(tenant?.Id ?? Guid.Empty);
        if (!Monitor.TryEnter(gate))
            return false;
        try
        {
            import();
            return true;
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    public static bool ProcessJob(AppDatabase db, Guid jobId)
    {
        if (db == null || jobId == Guid.Empty)
            return false;

        var owner = db.InquiryImportJobSet.Where(j => j.Id == jobId)
            .Select(j => (Guid?)j.Tenant.Id).FirstOrDefault();
        var gate = GateFor(owner ?? Guid.Empty);
        if (!Monitor.TryEnter(gate, GateWait))
        {
            App.Log.Info($"InquiryImportJobRunner: job {jobId} waits, another import of the company is running.");
            return false;
        }

        try
        {
            var done = ProcessUnderGate(db, jobId);
            if (owner is Guid tenantId)
            {
                var seen = new HashSet<Guid> { jobId };
                for (;;)
                {
                    var next = db.InquiryImportJobSet
                        .Where(j => j.Tenant.Id == tenantId && j.Status == InquiryImportJobStatus.PENDING)
                        .OrderBy(j => j.DateCreated).Select(j => j.Id).ToList()
                        .Where(id => !seen.Contains(id)).Take(1).ToList();
                    if (next.Count == 0)
                        break;
                    seen.Add(next[0]);
                    ProcessUnderGate(db, next[0]);
                }
            }
            return done;
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    private static bool ProcessUnderGate(AppDatabase db, Guid jobId)
    {
        var job = db.InquiryImportJobSet.FirstOrDefault(j => j.Id == jobId);
        if (job == null)
        {
            App.Log.Warning($"InquiryImportJobRunner: job {jobId} was not found.");
            return false;
        }

        var now = DateTime.Now;
        if (!CanStart(job.Status?.Code, job.StartedAt, now, ProcessStartedAt))
            return false;

        if (job.SourceCsv == null || !job.SourceCsv.HasAnyRevision())
        {
            if (job.Status == InquiryImportJobStatus.PENDING && now - job.DateCreated < MissingSourceGracePeriod)
            {
                App.Log.Debug($"InquiryImportJobRunner: job {jobId} has no SourceCsv yet (freshly created), deferring.");
                return false;
            }

            FailJob(db, job, "Source CSV file is missing.");
            return false;
        }

        var tenant = job.Tenant;
        using var tenantScope = TenantRun.Enter(tenant);
        using var languageScope = Texts.For(tenant);

        return RunJobLocked(db, job);
    }

    public static string DrainPending(AppDatabase db)
    {
        if (db == null)
            return "";

        var processed = 0;
        var failed = 0;
        TenantRun.Each(db, "InquiryImportJobs", tenant =>
        {
            var candidates = Scope.OfTenant(db, tenant, db.InquiryImportJobSet)
                .Where(j => j.Status == InquiryImportJobStatus.PENDING || j.Status == InquiryImportJobStatus.RUNNING)
                .OrderBy(j => j.DateCreated)
                .Select(j => j.Id)
                .ToList();

            foreach (var id in candidates)
            {
                if (ProcessJob(db, id))
                    processed++;
                else if (db.InquiryImportJobSet.Any(j => j.Id == id && j.Status == InquiryImportJobStatus.FAILED))
                    failed++;
            }
        });

        if (processed == 0 && failed == 0)
            return "";
        return $"processed {processed} import job(s)" + (failed > 0 ? $", {failed} failed" : "");
    }

    private static bool RunJobLocked(AppDatabase db, InquiryImportJob job)
    {
        try
        {
            var setting = job.InquirySource;
            if (setting == null)
            {
                FailJob(db, job, "InquirySource is missing on the import job.");
                return false;
            }

            if (setting.DefaultUser == null)
            {
                FailJob(db, job, $"InquirySource '{setting.Name}' has no DefaultUser.");
                return false;
            }

            if (!InquiryUtils.EntryTemplatesOf(setting).Any())
            {
                FailJob(db, job, $"InquirySource '{setting.Name}' has no DefaultActivity.");
                return false;
            }

            job.Status = InquiryImportJobStatus.RUNNING;
            job.StartedAt = DateTime.Now;
            job.LastError = "";
            db.SaveChangesWithoutEventPropagation();

            var csvBytes = job.SourceCsv.GetLatestRevision()!.Content;
            var parsed = InquiryImportUtils.ParseCsv(csvBytes);

            if (job.TotalRows != parsed.Count)
            {
                job.TotalRows = parsed.Count;
                db.SaveChangesWithoutEventPropagation();
            }

            var startOffset = InquiryImportUtils.ClampResumeOffset(job.ProcessedRows, parsed.Count);
            var reportRows = new List<InquiryImportRow>(parsed.Count);
            for (var i = 0; i < startOffset; i++)
                reportRows.Add(InquiryImportUtils.MapResumedRow(parsed[i], i + 2));

            var identityIndex = InquiryImportIdentityIndex.Load(db);

            for (var offset = startOffset; offset < parsed.Count; offset += InquiryImportUtils.ChunkSize)
            {
                var count = Math.Min(InquiryImportUtils.ChunkSize, parsed.Count - offset);
                var chunkRows = InquiryImportUtils.AnalyzeSlice(parsed, offset, count, identityIndex);

                InquiryImportUtils.PlaceAsInquiries(db, setting, chunkRows, job.Owner);

                var counts = InquiryImportUtils.CountChunk(chunkRows);
                job.ProcessedRows = offset + count;
                job.CreatedCount += counts.Created;
                job.DuplicateCount += counts.Duplicate;
                job.InvalidCount += counts.Invalid;
                job.ErrorCount += counts.Error;
                db.SaveChangesWithoutEventPropagation();

                reportRows.AddRange(chunkRows);
            }

            var reportBytes = InquiryImportUtils.BuildReportCsv(reportRows);
            if (job.ReportCsv == null)
                db.SaveChangesWithoutEventPropagation();
            job.ReportCsv?.AddRevision("import-report.csv", reportBytes);

            job.Status = InquiryImportJobStatus.DONE;
            job.FinishedAt = DateTime.Now;
            job.LastError = "";
            db.SaveChangesWithoutEventPropagation();

            App.Log.Info($"InquiryImportJobRunner: finished job '{job.Name}' ({job.Id}) - total {job.TotalRows}, created {job.CreatedCount}, duplicates {job.DuplicateCount}, invalid {job.InvalidCount}, errors {job.ErrorCount}.");
            return true;
        }
        catch (Exception ex)
        {
            App.Log.Error($"InquiryImportJobRunner: job '{job.Name}' ({job.Id}) failed", ex);
            FailJob(db, job, ex.Message);
            return false;
        }
    }

    private static void FailJob(AppDatabase db, InquiryImportJob job, string reason)
    {
        try
        {
            job.Status = InquiryImportJobStatus.FAILED;
            job.LastError = InquiryImportUtils.TruncateError(reason);
            job.FinishedAt = DateTime.Now;
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Error($"InquiryImportJobRunner: could not save FAILED state for job {job?.Id}", ex);
        }
    }

    private static object GateFor(Guid tenantId)
    {
        lock (GateByTenant)
        {
            if (!GateByTenant.TryGetValue(tenantId, out var gate))
            {
                gate = new object();
                GateByTenant[tenantId] = gate;
            }
            return gate;
        }
    }
}
