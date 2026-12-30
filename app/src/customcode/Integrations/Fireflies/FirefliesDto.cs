namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

public class FirefliesDto
{

    public class UserInfo
    {
        public class UserResponse
        {
            [JsonPropertyName("user")]
            public UserDto User { get; set; } = null!;
        }

        public class UserDto
        {
            [JsonPropertyName("user_id")]
            public string UserId { get; set; } = null!;

            [JsonPropertyName("email")]
            public string Email { get; set; } = null!;

            [JsonPropertyName("name")]
            public string Name { get; set; } = null!;
        }
    }

    public class Transcripts
    {
        public class DataResponse
        {
            [JsonPropertyName("user")]
            public User User { get; set; } = null!;

            [JsonPropertyName("transcripts")]
            public List<Transcript> Transcripts { get; set; } = new();
        }

        public class User
        {
            [JsonPropertyName("recent_transcript")]
            public string RecentTranscript { get; set; } = null!;

            [JsonPropertyName("recent_meeting")]
            public string RecentMeeting { get; set; } = null!;

            [JsonPropertyName("user_id")]
            public string UserId { get; set; } = null!;

            [JsonPropertyName("is_calendar_in_sync")]
            public bool IsCalendarInSync { get; set; }
        }

        public class Transcript
        {
            [JsonPropertyName("id")]
            public string Id { get; set; } = null!;

            [JsonPropertyName("title")]
            public string Title { get; set; } = null!;

            [JsonPropertyName("audio_url")]
            public string AudioUrl { get; set; }

            [JsonPropertyName("duration")]
            public double Duration { get; set; }

            [JsonPropertyName("transcript_url")]
            public string TranscriptUrl { get; set; } = null!;

            [JsonPropertyName("dateString")]
            public string DateString { get; set; } = null!;

            [JsonPropertyName("calendar_id")]
            public string CalendarId { get; set; } = null!;

            [JsonPropertyName("cal_id")]
            public string CalId { get; set; } = null!;

            [JsonPropertyName("calendar_type")]
            public string CalendarType { get; set; } = null!;

            [JsonPropertyName("meeting_link")]
            public string MeetingLink { get; set; } = null!;

            [JsonPropertyName("participants")]
            public List<string> Participants { get; set; } = new();

            [JsonPropertyName("date")]
            public long Date { get; set; }

            [JsonPropertyName("summary")]
            public Summary Summary { get; set; } = null!;
        }

        public class Summary
        {
            [JsonPropertyName("shorthand_bullet")]
            public string ShorthandBullet { get; set; } = null!;

            [JsonPropertyName("notes")]
            public string Notes { get; set; } = null!;

            [JsonPropertyName("overview")]
            public string Overview { get; set; } = null!;
        }
    }

    public class SingleTranscript
    {
        public class DataResponse
        {
            [JsonPropertyName("transcript")]
            public Transcript Transcript { get; set; } = null!;
        }

        public class Transcript
        {
            [JsonPropertyName("id")]
            public string Id { get; set; } = null!;

            [JsonPropertyName("title")]
            public string Title { get; set; } = null!;

            [JsonPropertyName("audio_url")]
            public string AudioUrl { get; set; }

            [JsonPropertyName("host_email")]
            public string HostEmail { get; set; } = null!;

            [JsonPropertyName("organizer_email")]
            public string OrganizerEmail { get; set; } = null!;

            [JsonPropertyName("date")]
            public long Date { get; set; }

            [JsonPropertyName("duration")]
            public double Duration { get; set; }

            [JsonPropertyName("transcript_url")]
            public string TranscriptUrl { get; set; } = null!;

            [JsonPropertyName("dateString")]
            public string DateString { get; set; } = null!;

            [JsonPropertyName("calendar_id")]
            public string CalendarId { get; set; } = null!;

            [JsonPropertyName("cal_id")]
            public string CalId { get; set; } = null!;

            [JsonPropertyName("calendar_type")]
            public string CalendarType { get; set; } = null!;

            [JsonPropertyName("meeting_link")]
            public string MeetingLink { get; set; } = null!;

            [JsonPropertyName("workspace_users")]
            public List<string> WorkspaceUsers { get; set; } = new();

            [JsonPropertyName("user")]
            public TranscriptUser User { get; set; } = null!;

            [JsonPropertyName("summary")]
            public Summary Summary { get; set; } = null!;

            [JsonPropertyName("meeting_info")]
            public AssignMeeting.MeetingInfoDto MeetingInfo { get; set; }

            [JsonPropertyName("speakers")]
            public List<SpeakerDto> Speakers { get; set; }
        }

        public class TranscriptUser
        {
            [JsonPropertyName("user_id")]
            public string UserId { get; set; } = null!;

            [JsonPropertyName("email")]
            public string Email { get; set; } = null!;

            [JsonPropertyName("name")]
            public string Name { get; set; } = null!;
        }

        public class Summary
        {
            [JsonPropertyName("action_items")]
            public string ActionItems { get; set; } = null!;

            [JsonPropertyName("shorthand_bullet")]
            public string ShorthandBullet { get; set; } = null!;

            [JsonPropertyName("notes")]
            public string Notes { get; set; } = null!;

            [JsonPropertyName("overview")]
            public string Overview { get; set; } = null!;
        }
    }

    public class AssignMeeting
    {
        [JsonPropertyName("data")]
        public DataDto Data { get; set; }

        public class DataDto
        {
            [JsonPropertyName("transcript")]
            public TranscriptDto Transcript { get; set; }
        }

        public class TranscriptDto
        {
            [JsonPropertyName("id")]
            public string Id { get; set; }

            [JsonPropertyName("title")]
            public string Title { get; set; }

            [JsonPropertyName("host_email")]
            public string HostEmail { get; set; }

            [JsonPropertyName("organizer_email")]
            public string OrganizerEmail { get; set; }

            [JsonPropertyName("date")]
            public long Date { get; set; }

            [JsonPropertyName("duration")]
            public double Duration { get; set; }

            [JsonPropertyName("transcript_url")]
            public string TranscriptUrl { get; set; }

            [JsonPropertyName("dateString")]
            public string DateString { get; set; }

            [JsonPropertyName("calendar_id")]
            public string CalendarId { get; set; }

            [JsonPropertyName("cal_id")]
            public string CalId { get; set; }

            [JsonPropertyName("calendar_type")]
            public string CalendarType { get; set; }

            [JsonPropertyName("meeting_link")]
            public string MeetingLink { get; set; }

            [JsonPropertyName("workspace_users")]
            public List<string> WorkspaceUsers { get; set; }

            [JsonPropertyName("participants")]
            public List<string> Participants { get; set; }

            [JsonPropertyName("user")]
            public UserDto User { get; set; }

            [JsonPropertyName("meeting_info")]
            public MeetingInfoDto MeetingInfo { get; set; }

            [JsonPropertyName("speakers")]
            public List<SpeakerDto> Speakers { get; set; }
        }

        public class UserDto
        {
            [JsonPropertyName("user_id")]
            public string UserId { get; set; }

            [JsonPropertyName("email")]
            public string Email { get; set; }

            [JsonPropertyName("name")]
            public string Name { get; set; }
        }

        public class MeetingInfoDto
        {
            [JsonPropertyName("summary_status")]
            public string SummaryStatus { get; set; }

            [JsonPropertyName("silent_meeting")]
            public bool? SilentMeeting { get; set; }

            [JsonPropertyName("fred_joined")]
            public bool? FredJoined { get; set; }
        }
    }

    public class SpeakerDto
    {
        [JsonPropertyName("id")]
        public System.Text.Json.JsonElement Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }
    }

    public class Webhook
    {
        [JsonPropertyName("meeting_id")]
        public string MeetingId { get; set; }

        [JsonPropertyName("event")]
        public string Event { get; set; }

        [JsonPropertyName("clientReferenceId")]
        public string ClientReferenceId { get; set; }

        [JsonPropertyName("data")]
        public DataDto Data { get; set; }

        public class DataDto
        {
            [JsonPropertyName("transcript")]
            public TranscriptDto Transcript { get; set; }
        }

        public class TranscriptDto
        {
            [JsonPropertyName("title")]
            public string Title { get; set; }

            [JsonPropertyName("date")]
            public long Date { get; set; }

            [JsonPropertyName("audio_url")]
            public string AudioUrl { get; set; }

            [JsonPropertyName("participants")]
            public List<string> Participants { get; set; }

            [JsonPropertyName("summary")]
            public string Summary { get; set; }
        }
    }

}
