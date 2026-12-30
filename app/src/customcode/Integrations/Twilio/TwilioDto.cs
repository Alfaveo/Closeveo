namespace Closeveo;

using System.Text.Json.Serialization;

public class TwilioDto
{
    public class MakeCall
    {
        [JsonPropertyName("sid")]
        public string Sid { get; set; } = string.Empty;

        [JsonPropertyName("to_formatted")]
        public string ToFormatted { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("subresource_uris")]
        public MakeCallUrisDto SubresourceUris { get; set; } = new();
    }

    public class MakeCallUrisDto
    {
        [JsonPropertyName("recordings")]
        public string Recordings { get; set; } = string.Empty;
    }

    public class RecordingsList
    {
        [JsonPropertyName("recordings")]
        public List<RecordingItem> Recordings { get; set; } = [];
    }

    public class RecordingItem
    {
        [JsonPropertyName("sid")]
        public string Sid { get; set; } = string.Empty;

        [JsonPropertyName("call_sid")]
        public string CallSid { get; set; } = string.Empty;

        [JsonPropertyName("duration")]
        public string Duration { get; set; } = string.Empty;

        [JsonPropertyName("date_created")]
        public string DateCreated { get; set; } = string.Empty;
    }

    public class CallsList
    {
        [JsonPropertyName("calls")]
        public List<CallItem> Calls { get; set; } = [];
    }

    public class CallItem
    {
        [JsonPropertyName("sid")]
        public string Sid { get; set; } = string.Empty;
    }

    public class Recording
    {
        public string CallSid { get; init; } = string.Empty;
        public string RecordSid { get; init; } = string.Empty;
        public byte[] Data { get; init; } = [];
    }
}
