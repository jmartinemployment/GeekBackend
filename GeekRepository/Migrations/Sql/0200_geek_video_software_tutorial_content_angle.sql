-- 0200: allow the 'software_tutorial' content angle on video projects (0199 is already applied in schema_migrations).
-- Replaces the check 0199 created. Every value it allowed is still allowed, so existing rows stay valid.

ALTER TABLE geek_video.video_projects DROP CONSTRAINT IF EXISTS ck_video_projects_content_angle;
ALTER TABLE geek_video.video_projects ADD CONSTRAINT ck_video_projects_content_angle
    CHECK (content_angle IN ('tool_overview', 'educational', 'problem', 'prize', 'news', 'software_tutorial'));
