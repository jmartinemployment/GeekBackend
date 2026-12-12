-- Convert clickable links (https://, http://, www.) in existing ad captions (post_type = 'graphic')
-- to plain URL text (for example, geekatyourspot.com/tools/...) so no ad caption includes a clickable link.
-- Recomputes validation_content_hash on already-scheduled posts to stay byte-identical with
-- UnifiedCopyGuardrail.ComputeContentHash(platform, "bodyText", bodyText).
-- Additive and idempotent.

WITH cleaned_drafts AS (
    SELECT
        id,
        regexp_replace(
            regexp_replace(body_text, '\m(?:https?://(?:www\.)?|www\.)', '', 'gi'),
            '^(Learn more: [^\r\n]+)/+$',
            '\1',
            'gmn'
        ) AS new_body
    FROM content_creator.agent_run_drafts
    WHERE post_type = 'graphic'
      AND body_text ~* '\m(?:https?://|www\.)'
)
UPDATE content_creator.agent_run_drafts AS d
SET body_text = c.new_body,
    validation_content_hash = NULL,
    updated_at = now()
FROM cleaned_drafts AS c
WHERE d.id = c.id
  AND d.body_text IS DISTINCT FROM c.new_body;

WITH cleaned_posts AS (
    SELECT
        id,
        platform,
        regexp_replace(
            regexp_replace(body_text, '\m(?:https?://(?:www\.)?|www\.)', '', 'gi'),
            '^(Learn more: [^\r\n]+)/+$',
            '\1',
            'gmn'
        ) AS new_body
    FROM geek_publishing.posts
    WHERE post_type = 'graphic'
      AND status = 'scheduled'
      AND body_text ~* '\m(?:https?://|www\.)'
)
UPDATE geek_publishing.posts AS p
SET body_text = c.new_body,
    validation_content_hash = CASE
        WHEN p.validation_content_hash IS NULL THEN NULL
        ELSE 'sha256:' || encode(
            sha256(
                convert_to(c.platform, 'UTF8')
                || decode('00', 'hex')
                || convert_to('bodyText', 'UTF8')
                || decode('00', 'hex')
                || convert_to(replace(c.new_body, chr(13) || chr(10), chr(10)), 'UTF8')
            ),
            'hex'
        )
    END,
    updated_at = now()
FROM cleaned_posts AS c
WHERE p.id = c.id
  AND p.body_text IS DISTINCT FROM c.new_body;
