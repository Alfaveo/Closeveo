namespace Closeveo;

public static class FirefliesQueries
{
    public const string GetUser = @"
        query User {
            user {
                user_id
                email
                name
            }
        }";

    public const string GetSingleTranscriptAudio = @"
query Transcript($Id: String!) {
  transcript(id: $Id) {
    id
    title
    audio_url
    meeting_info {
      silent_meeting
    }
    speakers {
      id
      name
    }
  }
}";

    public const string GetTranscripts = @"
        query GetTranscriptsQuery($from: DateTime!, $to: DateTime!, $limit: Int) {
            user {
                recent_transcript
                recent_meeting
                user_id
                is_calendar_in_sync
            }
            transcripts(mine: true, fromDate: $from, toDate: $to, limit: $limit) {
                id
                title
                duration
                transcript_url
                dateString
                calendar_id
                cal_id
                calendar_type
                meeting_link
                participants
                date
                summary {
                    action_items
                    shorthand_bullet
                    notes
                    overview
                }
            }
        }";

    public const string AssignMeeting = @"
        query User($Id: String!) {
            transcript(id: $Id) {
                id
                title
                host_email
                organizer_email
                participants
                date
                duration
                transcript_url
                dateString
                calendar_id
                cal_id
                calendar_type
                meeting_link
                workspace_users
                user {
                    user_id
                    email
                    name
                }
                meeting_info {
                    summary_status
                    silent_meeting
                    fred_joined
                }
                speakers {
                    id
                    name
                }
            }
        }";

    public const string GetSingleTranscript = @"
        query GetTranscriptQuery($Id: String!) {
            transcript(id: $Id) {
                id
                title
                host_email
                organizer_email
                participants
                date
                duration
                transcript_url
                dateString
                calendar_id
                cal_id
                calendar_type
                meeting_link
                workspace_users
                user {
                    user_id
                    email
                    name
                }
                summary {
                    action_items
                    shorthand_bullet
                    notes
                    overview
                }
            }
        }";
}
