namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

public sealed class InquiryImportRow
{
    public int RowNumber { get; set; }
    public string Ico { get; set; } = "";
    public string Vat { get; set; } = "";
    public string SubjectName { get; set; } = "";
    public string Website { get; set; } = "";
    public string Email { get; set; } = "";
    public string Mobile { get; set; } = "";
    public string Phone { get; set; } = "";
    public string ContactPhone { get; set; } = "";
    public string QualificationNote { get; set; } = "";
    public string Result { get; set; } = "";
    public string Detail { get; set; } = "";

    public bool IsInvalid { get; set; }

    public bool ShouldCreate => Result == InquiryImportUtils.Created;
}

public readonly struct InquiryImportChunkCounts
{
    public int Created { get; }
    public int Duplicate { get; }
    public int Invalid { get; }
    public int Error { get; }
    public int Total => Created + Duplicate + Invalid + Error;

    public InquiryImportChunkCounts(int created, int duplicate, int invalid, int error)
    {
        Created = created;
        Duplicate = duplicate;
        Invalid = invalid;
        Error = error;
    }
}

public sealed class InquiryImportIdentityIndex
{
    public HashSet<string> Emails { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Phones { get; } = new HashSet<string>(StringComparer.Ordinal);
    public HashSet<string> KnownCompanyIcos { get; } = new HashSet<string>(StringComparer.Ordinal);
    public HashSet<string> ActiveCompanyIcos { get; } = new HashSet<string>(StringComparer.Ordinal);
    public HashSet<string> ProcessedIcos { get; } = new HashSet<string>(StringComparer.Ordinal);

    public static InquiryImportIdentityIndex Load(AppDatabase db)
    {
        var index = new InquiryImportIdentityIndex();
        if (db == null)
            return index;

        foreach (var company in TenantMatch.Companies(db).AsEnumerable())
        {
            var ico = InquiryImportUtils.NormalizeIco(company.ICO);
            if (!string.IsNullOrEmpty(ico))
                index.KnownCompanyIcos.Add(ico);
        }

        foreach (var contact in TenantMatch.Contacts(db).AsEnumerable())
        {
            index.AddEmail(contact.Email);
            index.AddPhone(contact.Phone);

            var companyIco = InquiryImportUtils.NormalizeIco(contact.Company?.ICO);
            if (!string.IsNullOrEmpty(companyIco))
                index.ActiveCompanyIcos.Add(companyIco);
        }

        foreach (var deal in TenantMatch.Deals(db).AsEnumerable())
        {
            if (deal.DealStage == DealStage._7WON || deal.DealStage == DealStage._9LOST || deal.DealStage == DealStage._8MERGED)
                continue;

            var companyIco = InquiryImportUtils.NormalizeIco(deal.Company?.ICO);
            if (!string.IsNullOrEmpty(companyIco))
                index.ActiveCompanyIcos.Add(companyIco);
        }

        return index;
    }

    public void AddEmail(string email)
    {
        var normalized = InquiryImportUtils.NormalizeEmail(email);
        if (!string.IsNullOrEmpty(normalized))
            Emails.Add(normalized);
    }

    public void AddPhone(string phone)
        => AddNormalizedPhone(PhoneUtils.Normalize(phone));

    public void AddNormalizedPhone(string phone)
    {
        if (!string.IsNullOrEmpty(phone))
            Phones.Add(phone);
    }
}

public static class InquiryImportUtils
{
    public const string Created = "CREATED";
    public const string Error = "ERROR";
    public const string SkippedDuplicate = "SKIPPED_DUPLICATE";
    public const string SkippedCompanyActive = "SKIPPED_COMPANY_ACTIVE";
    public const string ProcessedBeforeResume = "PROCESSED_BEFORE_RESUME";

    public const int BackgroundRowThreshold = 100;

    public const int ChunkSize = 50;

    public static bool ShouldRunInBackground(int rowCount, bool dryRun, bool runInBackground)
        => !dryRun && (runInBackground || rowCount > BackgroundRowThreshold);

    public static int ClampResumeOffset(long processedRows, int totalRows)
    {
        if (totalRows <= 0 || processedRows <= 0)
            return 0;
        if (processedRows >= totalRows)
            return totalRows;
        return (int)processedRows;
    }

    public static string BuildJobName(string fileName, string settingName, DateTime now)
    {
        var cleanFile = string.IsNullOrWhiteSpace(fileName) ? "inquiries.csv" : fileName.Trim();
        var cleanSetting = string.IsNullOrWhiteSpace(settingName) ? "" : settingName.Trim();
        var stamp = now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(cleanSetting)
            ? $"{cleanFile} ({stamp})"
            : $"{cleanFile} - {cleanSetting} ({stamp})";
    }

    public static string TruncateError(string message, int maxLength = 2000)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "";
        var trimmed = message.Trim();
        if (maxLength <= 0 || trimmed.Length <= maxLength)
            return trimmed;
        return trimmed.Substring(0, maxLength);
    }

    public static InquiryImportChunkCounts CountChunk(IEnumerable<InquiryImportRow> rows)
    {
        var created = 0;
        var duplicate = 0;
        var invalid = 0;
        var error = 0;
        foreach (var row in rows ?? Enumerable.Empty<InquiryImportRow>())
        {
            if (row == null)
                continue;
            switch (row.Result)
            {
                case Created:
                    created++;
                    break;
                case SkippedDuplicate:
                case SkippedCompanyActive:
                    duplicate++;
                    break;
                case Error:
                    if (row.IsInvalid)
                        invalid++;
                    else
                        error++;
                    break;
            }
        }
        return new InquiryImportChunkCounts(created, duplicate, invalid, error);
    }

    public static List<Dictionary<string, string>> ParseCsv(byte[] content)
    {
        if (content == null || content.Length == 0)
            throw new FormatException("The CSV file is empty.");

        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(content);
        }
        catch (DecoderFallbackException ex)
        {
            throw new FormatException("The CSV file is not valid UTF-8.", ex);
        }

        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text.Substring(1);

        var delimiter = DetectDelimiter(text);
        var records = ParseRecords(text, delimiter);
        if (records.Count == 0 || records[0].All(string.IsNullOrWhiteSpace))
            throw new FormatException("The CSV file has no header.");

        var headers = new List<string>();
        var usedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < records[0].Count; i++)
        {
            var header = NormalizeHeader(records[0][i]);
            if (string.IsNullOrEmpty(header))
                header = $"column{i + 1}";
            if (!usedHeaders.Add(header))
                throw new FormatException($"The CSV contains a duplicate column '{records[0][i]}'.");
            headers.Add(header);
        }

        var result = new List<Dictionary<string, string>>();
        foreach (var record in records.Skip(1))
        {
            if (record.All(string.IsNullOrWhiteSpace))
                continue;

            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < headers.Count; i++)
                row[headers[i]] = i < record.Count ? (record[i] ?? "").Trim() : "";
            result.Add(row);
        }

        return result;
    }

    public static List<InquiryImportRow> Analyze(AppDatabase db, byte[] content)
    {
        var parsed = ParseCsv(content);
        var index = InquiryImportIdentityIndex.Load(db);
        return AnalyzeSlice(parsed, 0, parsed.Count, index);
    }

    public static List<InquiryImportRow> AnalyzeSlice(
        IReadOnlyList<Dictionary<string, string>> parsed,
        int startIndex,
        int count,
        InquiryImportIdentityIndex index)
    {
        var rows = new List<InquiryImportRow>();
        if (parsed == null || parsed.Count == 0 || count <= 0)
            return rows;

        index ??= new InquiryImportIdentityIndex();
        var start = Math.Max(0, startIndex);
        var end = Math.Min(parsed.Count, start + count);

        for (var i = start; i < end; i++)
        {
            var source = parsed[i];
            var row = MapRow(source, i + 2);
            var normalizedEmail = NormalizeEmail(row.Email);
            var normalizedMobile = PhoneUtils.Normalize(row.Mobile);
            var normalizedPhone = PhoneUtils.Normalize(row.Phone);

            if (string.IsNullOrEmpty(normalizedEmail)
                && string.IsNullOrEmpty(normalizedMobile)
                && string.IsNullOrEmpty(normalizedPhone)
                && string.IsNullOrEmpty(row.Ico))
            {
                row.Result = Error;
                row.IsInvalid = true;
                row.Detail = "no identity (no e-mail, phone, or company ID)";
            }
            else if (!string.IsNullOrEmpty(normalizedEmail) && index.Emails.Contains(normalizedEmail))
            {
                row.Result = SkippedDuplicate;
                row.Detail = "duplicate e-mail";
            }
            else if ((!string.IsNullOrEmpty(normalizedMobile) && index.Phones.Contains(normalizedMobile))
                || (!string.IsNullOrEmpty(normalizedPhone) && index.Phones.Contains(normalizedPhone)))
            {
                row.Result = SkippedDuplicate;
                row.Detail = "duplicate phone";
            }
            else if (!string.IsNullOrEmpty(row.Ico) && index.ProcessedIcos.Contains(row.Ico))
            {
                row.Result = SkippedDuplicate;
                row.Detail = "duplicate company ID (IČO) in the imported file";
            }
            else if (!string.IsNullOrEmpty(row.Ico)
                && index.KnownCompanyIcos.Contains(row.Ico)
                && index.ActiveCompanyIcos.Contains(row.Ico))
            {
                row.Result = SkippedCompanyActive;
                row.Detail = "the company already has a contact or an open deal";
            }
            else
            {
                row.Result = Created;
                row.Detail = !string.IsNullOrEmpty(row.Ico) && index.KnownCompanyIcos.Contains(row.Ico)
                    ? "known company"
                    : "";
            }

            if (row.ShouldCreate)
            {
                index.AddEmail(normalizedEmail);
                index.AddNormalizedPhone(normalizedMobile);
                index.AddNormalizedPhone(normalizedPhone);
                if (!string.IsNullOrEmpty(row.Ico))
                    index.ProcessedIcos.Add(row.Ico);
            }

            rows.Add(row);
        }

        return rows;
    }

    public static InquiryImportRow MapResumedRow(Dictionary<string, string> source, int rowNumber)
    {
        var row = MapRow(source ?? new Dictionary<string, string>(), rowNumber);
        row.Result = ProcessedBeforeResume;
        row.Detail = "processed before restart";
        return row;
    }

    public static byte[] BuildReportCsv(IEnumerable<InquiryImportRow> rows)
    {
        const string Eol = "\n";

        var output = new StringBuilder();
        output.Append("row;ico;name;email;phone;result;detail").Append(Eol);

        foreach (var row in rows ?? Enumerable.Empty<InquiryImportRow>())
        {
            output.Append(Escape(row.RowNumber.ToString(CultureInfo.InvariantCulture))).Append(';')
                .Append(Escape(row.Ico)).Append(';')
                .Append(Escape(row.SubjectName)).Append(';')
                .Append(Escape(row.Email)).Append(';')
                .Append(Escape(row.ContactPhone)).Append(';')
                .Append(Escape(row.Result)).Append(';')
                .Append(Escape(row.Detail)).Append(Eol);
        }

        var body = new UTF8Encoding(false).GetBytes(output.ToString());
        var preamble = Encoding.UTF8.GetPreamble();
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    public static void PlaceAsInquiries(AppDatabase db, InquirySource setting, IEnumerable<InquiryImportRow> rows, AppUser currentUser)
    {
        var list = (rows ?? Enumerable.Empty<InquiryImportRow>()).Where(r => r.ShouldCreate).ToList();
        if (db == null || setting == null || list.Count == 0)
            return;

        var tenant = setting.Tenant ?? TenantMatch.TenantOf(db);
        var batch = IntakePlacement.Batch.Start(db, tenant);
        foreach (var row in list)
        {
            try
            {
                IntakePlacement.Place(db, new IntakePlacement.Request
                {
                    Channel = IntakePlacement.Channel.Active,
                    Origin = "Inquiry import",
                    Tenant = tenant,
                    Source = setting,
                    Title = row.SubjectName,
                    CompanyName = row.SubjectName,
                    CompanyIco = row.Ico,
                    CompanyVat = row.Vat,
                    CompanyWeb = row.Website,
                    Email = row.Email,
                    Phone = row.ContactPhone,
                    Message = row.QualificationNote,
                    Owner = setting.DefaultUser,
                    CurrentUser = currentUser,
                    CompleteFromRegistry = false,
                    Batch = batch,
                });
            }
            catch (Exception ex)
            {
                App.Log.Error($"Inquiry import: row {row.RowNumber} could not be placed as an inquiry", ex);
                row.Result = Error;
                row.IsInvalid = false;
                row.Detail = "the inquiry could not be created: " + ex.Message;
            }
        }
    }

    public static InquiryImportRow ErrorRow(string detail)
    {
        return new InquiryImportRow
        {
            RowNumber = 0,
            Result = Error,
            Detail = detail ?? "Unknown import error."
        };
    }

    public static string BuildSummary(IEnumerable<InquiryImportRow> rows, bool dryRun)
    {
        var list = (rows ?? Enumerable.Empty<InquiryImportRow>()).ToList();
        var created = list.Count(r => r.Result == Created);
        var duplicates = list.Count(r => r.Result == SkippedDuplicate);
        var active = list.Count(r => r.Result == SkippedCompanyActive);
        var errors = list.Count(r => r.Result == Error);
        var prefix = dryRun ? "Dry run finished" : "Import finished";
        var createdLabel = dryRun ? "to create" : "created";
        return $"{prefix}: {createdLabel} {created}, duplicates {duplicates}, active companies {active}, errors {errors}.";
    }

    public static string NormalizeIco(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var digits = new string(value.Where(char.IsDigit).ToArray());
        if (digits.Length == 0)
            return "";
        return digits.Length < 8 ? digits.PadLeft(8, '0') : digits;
    }

    public static string NormalizeEmail(string email)
        => string.IsNullOrWhiteSpace(email) ? "" : email.Trim().ToLowerInvariant();

    private static InquiryImportRow MapRow(Dictionary<string, string> source, int rowNumber)
    {
        var mobile = Value(source, "mobile");
        var phone = Value(source, "phone");
        return new InquiryImportRow
        {
            RowNumber = rowNumber,
            Ico = NormalizeIco(Value(source, "regno")),
            Vat = Value(source, "vatno"),
            SubjectName = Value(source, "subjectname"),
            Website = Value(source, "website"),
            Email = Value(source, "email"),
            Mobile = mobile,
            Phone = phone,
            ContactPhone = !string.IsNullOrWhiteSpace(mobile) ? mobile : phone,
            QualificationNote = BuildQualificationNote(source, mobile, phone),
        };
    }

    private static string BuildQualificationNote(Dictionary<string, string> source, string mobile, string phone)
    {

        var lines = new List<string>();
        AddNoteLine(lines, "Industry", Value(source, "majorindustrycategory"));
        AddNoteLine(lines, "Employees", Value(source, "employees"));

        var municipality = Value(source, "municipality");
        var region = Value(source, "region");
        var location = string.Join(", ", new[] { municipality, region }.Where(v => !string.IsNullOrWhiteSpace(v)));
        AddNoteLine(lines, "Location", location);
        AddNoteLine(lines, "Established", Value(source, "estabdate"));

        if (!string.IsNullOrWhiteSpace(mobile))
            AddNoteLine(lines, "Landline", phone);

        return string.Join("\n", lines);
    }

    private static void AddNoteLine(List<string> lines, string label, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            lines.Add($"{label}: {value.Trim()}");
    }

    private static string Value(Dictionary<string, string> row, string key)
        => row.TryGetValue(key, out var value) ? value ?? "" : "";

    private static string NormalizeHeader(string value)
    {
        var decomposed = (value ?? "").Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var normalized = new StringBuilder();
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(c))
                normalized.Append(c);
        }
        return normalized.ToString().Normalize(NormalizationForm.FormC);
    }

    private static char DetectDelimiter(string text)
    {
        var semicolons = 0;
        var commas = 0;
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                if (quoted && i + 1 < text.Length && text[i + 1] == '"')
                {
                    i++;
                    continue;
                }
                quoted = !quoted;
            }
            else if (!quoted && (c == '\r' || c == '\n'))
            {
                break;
            }
            else if (!quoted && c == ';')
            {
                semicolons++;
            }
            else if (!quoted && c == ',')
            {
                commas++;
            }
        }

        if (semicolons == 0 && commas == 0)
            throw new FormatException("The CSV header contains neither of the supported separators ';' and ','.");
        return semicolons >= commas ? ';' : ',';
    }

    private static List<List<string>> ParseRecords(string text, char delimiter)
    {
        var records = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var fieldStarted = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
                continue;
            }

            if (c == '"' && !fieldStarted && field.Length == 0)
            {
                quoted = true;
                fieldStarted = true;
            }
            else if (c == delimiter)
            {
                row.Add(field.ToString());
                field.Clear();
                fieldStarted = false;
            }
            else if (c == '\r' || c == '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                fieldStarted = false;
                records.Add(row);
                row = new List<string>();
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
            }
            else
            {
                field.Append(c);
                fieldStarted = true;
            }
        }

        if (quoted)
            throw new FormatException("The CSV contains an unclosed quote.");

        if (field.Length > 0 || fieldStarted || row.Count > 0)
        {
            row.Add(field.ToString());
            records.Add(row);
        }

        return records;
    }

    private static string Escape(string value)
    {
        value ??= "";
        if (value.IndexOfAny(new[] { ';', '"', '\r', '\n' }) < 0)
            return value;
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }
}
