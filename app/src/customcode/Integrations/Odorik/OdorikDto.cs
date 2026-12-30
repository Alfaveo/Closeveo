namespace Closeveo;

using System;
using System.Text.Json;
using System.Text.Json.Serialization;

public class OdorikDto
{
    public class CallResult
    {
        public bool Success { get; set; }
        public string CallId { get; set; }
        public string ErrorMessage { get; set; }
        public string RawProviderResponse { get; set; }
    }

    public class FileWebhook : ITenantPayload
    {

        public Guid? TenantId { get; set; }
        public string ContenType { get; set; }
        public string Token { get; set; }
        public string CallId { get; set; }
        public string Duration { get; set; }
        public string From { get; set; }
        public string To { get; set; }
        public string LineName { get; set; }
        public byte[] FileBytes { get; set; }
        public string FileName { get; set; }
        public string Time { get; set; }

        public FileWebhook(string contentType, string token)
        {
            ContenType = contentType;
            Token = token;
        }
    }

    public class Call
    {
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("date")] public DateTime Date { get; set; }

        private string _redirectionParentId = "";
        [JsonPropertyName("redirection_parent_id")]
        public string RedirectionParentId { get => _redirectionParentId; set => _redirectionParentId = value ?? ""; }

        private string _direction = "";
        [JsonPropertyName("direction")]
        public string Direction { get => _direction; set => _direction = value ?? ""; }

        private string _sourceNumber = "";
        [JsonPropertyName("source_number")]
        public string SourceNumber { get => _sourceNumber; set => _sourceNumber = value ?? ""; }

        private string _destinationNumber = "";
        [JsonPropertyName("destination_number")]
        public string DestinationNumber { get => _destinationNumber; set => _destinationNumber = value ?? ""; }

        [JsonPropertyName("length")] public int Length { get; set; }

        private string _status = "";
        [JsonPropertyName("status")]
        public string Status { get => _status; set => _status = value ?? ""; }

        [JsonPropertyName("line")] public long? Line { get; set; }

        private string _sipInCallId = "";
        [JsonPropertyName("sip_in_call_id")]
        public string SipInCallId { get => _sipInCallId; set => _sipInCallId = value ?? ""; }

        private string _sipOutCallId = "";
        [JsonPropertyName("sip_out_call_id")]
        public string SipOutCallId { get => _sipOutCallId; set => _sipOutCallId = value ?? ""; }

        [JsonPropertyName("active_call_id")] public long? ActiveCallId { get; set; }

        [JsonPropertyName("recording")] public JsonElement? Recording { get; set; }
    }

    public class OdorikActiveCall
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("source_number")]
        public string SourceNumber { get; set; }

        [JsonPropertyName("destination_number")]
        public string DestinationNumber { get; set; }

        [JsonPropertyName("destination_name")]
        public string DestinationName { get; set; }

        [JsonPropertyName("start_date")]
        public DateTime StartDate { get; set; }

        [JsonPropertyName("answer_date")]
        public DateTime? AnswerDate { get; set; }

        [JsonPropertyName("price_per_minute")]
        public decimal PricePerMinute { get; set; }

        [JsonPropertyName("line")]
        public long Line { get; set; }
    }

}
