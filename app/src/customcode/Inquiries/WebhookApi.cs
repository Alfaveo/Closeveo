namespace Closeveo;

using System.Text.Json;
using System.Text.Json.Serialization;

public class FlexibleStringConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, System.Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String: return reader.GetString();
            case JsonTokenType.Number:
                return reader.TryGetInt64(out var l) ? l.ToString() : reader.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture);
            case JsonTokenType.True:
            case JsonTokenType.False: return reader.GetBoolean().ToString();
            case JsonTokenType.Null: return null;
            case JsonTokenType.StartArray:
                {
                    var parts = new System.Collections.Generic.List<string>();
                    using var doc = JsonDocument.ParseValue(ref reader);
                    foreach (var item in doc.RootElement.EnumerateArray())
                        parts.Add(item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText());
                    return string.Join(", ", parts);
                }
            default:
                {
                    using var doc = JsonDocument.ParseValue(ref reader);
                    return doc.RootElement.GetRawText();
                }
        }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (value == null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }
}

public static class ApiCalCom
{
    public static class WebhookSerializer
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public static string Serialize(CalWebhookDto dto) => JsonSerializer.Serialize(dto, Options);
        public static CalWebhookDto Deserialize(string json) => JsonSerializer.Deserialize<CalWebhookDto>(json, Options);
    }

    public class CalWebhookDto
    {
        public string TriggerEvent { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public CalPayloadDto Payload { get; set; }
    }

    public class CalPayloadDto
    {
        public string Title { get; set; }
        public string EventTitle { get; set; }
        public DateTimeOffset StartTime { get; set; }
        public DateTimeOffset EndTime { get; set; }
        public string AdditionalNotes { get; set; }
        public string Description { get; set; }
        public string Type { get; set; }
        public int Length { get; set; }
        public string Uid { get; set; }
        public string SmsReminderNumber { get; set; }

        public string RescheduleUid { get; set; }

        [JsonConverter(typeof(FlexibleStringConverter))]
        public string RescheduleId { get; set; }

        [JsonConverter(typeof(FlexibleStringConverter))]
        public string RescheduledBy { get; set; }

        public string PreviousUid()
            => !string.IsNullOrWhiteSpace(RescheduleUid) ? RescheduleUid.Trim()
             : !string.IsNullOrWhiteSpace(RescheduleId) ? RescheduleId.Trim()
             : null;

        public string RescheduleRef()
            => $"rescheduleUid='{RescheduleUid ?? "-"}' rescheduleId='{RescheduleId ?? "-"}' rescheduledBy='{RescheduledBy ?? "-"}'";

        public CalPersonDto Organizer { get; set; }
        public List<CalAttendeeDto> Attendees { get; set; }
        public Dictionary<string, CalResponseDto> Responses { get; set; }
        public CalMetadataDto Metadata { get; set; }
    }

    public class CalPersonDto
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string Email { get; set; }
        public string Username { get; set; }
        public string TimeZone { get; set; }
        public CalLanguageDto Language { get; set; }
        public int UtcOffset { get; set; }
    }

    public class CalAttendeeDto
    {
        public string Name { get; set; }
        public string Email { get; set; }
        public string TimeZone { get; set; }
        public CalLanguageDto Language { get; set; }
        public string PhoneNumber { get; set; }
        public string FirstName { get; set; }
        public string LastName { get; set; }
        public int UtcOffset { get; set; }
    }

    public class CalLanguageDto
    {
        public string Locale { get; set; }
    }

    public class CalResponseDto
    {
        public string Label { get; set; }
        [JsonConverter(typeof(FlexibleStringConverter))]
        public string Value { get; set; }
        public bool IsHidden { get; set; }
    }

    public class CalMetadataDto
    {
        public string VideoCallUrl { get; set; }
    }

}

public static class ApiKonverzky
{
    public static class WebhookSerializer
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public static string Serialize(ReceivedFormWebhookDto dto)
        {
            return JsonSerializer.Serialize(dto, Options);
        }

        public static ReceivedFormWebhookDto Deserialize(string json)
        {
            return JsonSerializer.Deserialize<ReceivedFormWebhookDto>(json, Options);
        }
    }

    public class ReceivedFormWebhookDto
    {
        public string WebhookType { get; set; }
        public ProjectDto Project { get; set; }
        public CustomerInfoDto CustomerInfo { get; set; }
        public PageDto Page { get; set; }
        public List<FormDataDto> FormData { get; set; }
        public Dictionary<string, string> FormDataNamed { get; set; }
        public UtmDto UTM { get; set; }
        public List<SurveyItemDto> Survey { get; set; }
    }

    public class ProjectDto
    {
        public string Name { get; set; }
        public int Id { get; set; }
    }

    public class CustomerInfoDto
    {
        public string Name { get; set; }
        public string Email { get; set; }
        public string Phone { get; set; }
        public string Street { get; set; }
        public string PostalCode { get; set; }
        public string City { get; set; }
        public string Country { get; set; }
        public string VatNumber { get; set; }
        public string TaxNumber { get; set; }
        public string Company { get; set; }
        public string FirstName { get; set; }
        public string LastName { get; set; }
    }

    public class PageDto
    {
        public string Uri { get; set; }
        public int PageId { get; set; }
        public string Name { get; set; }
    }

    public class FormDataDto
    {
        public string Name { get; set; }
        public string Label { get; set; }
        public string Value { get; set; }
        public string Url { get; set; }
    }

    public class UtmDto
    {
        public string Source { get; set; }
        public string Medium { get; set; }
        public string Campaign { get; set; }
        public string Term { get; set; }
        public string Content { get; set; }
    }

    public class SurveyItemDto
    {
        public string Question { get; set; }

        [JsonConverter(typeof(FlexibleStringConverter))]
        public string Answer { get; set; }
    }

}

public static class ApiMeta
{
    public static class WebhookSerializer
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public static string Serialize(MetaLeadDto dto)
        {
            return JsonSerializer.Serialize(dto, Options);
        }

        public static MetaLeadDto Deserialize(string json)
        {
            return JsonSerializer.Deserialize<MetaLeadDto>(json, Options);
        }
    }

    public class MetaLeadDto
    {
        public string Source { get; set; }
        public string Country { get; set; }
        public string LeadId { get; set; }

        public string CreatedAt { get; set; }
        public string FullName { get; set; }
        public string Email { get; set; }
        public string Phone { get; set; }
        public string CompanySize { get; set; }
        public string Role { get; set; }
        public string BusinessActivity { get; set; }
        public string Platform { get; set; }
        public string CampaignName { get; set; }
        public string AdsetName { get; set; }
        public string AdName { get; set; }
        public string FormName { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement> Extra { get; set; }
    }
}
