-- 0187: Narrow SECURITY DEFINER function to query the earliest pending billing outbox
-- retry timestamp so VideoBillingOutboxDispatcher never strands backoff retries or
-- post-restart future-dated pending events while preserving zero idle polling.

CREATE OR REPLACE FUNCTION geek_video.get_next_billing_outbox_attempt_at()
RETURNS timestamptz
LANGUAGE sql
STABLE
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
    SELECT min(next_attempt_at)
      FROM geek_video.billing_outbox_events
     WHERE status = 'pending';
$$;

REVOKE ALL ON FUNCTION geek_video.get_next_billing_outbox_attempt_at() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.get_next_billing_outbox_attempt_at() TO geek_video_app;
