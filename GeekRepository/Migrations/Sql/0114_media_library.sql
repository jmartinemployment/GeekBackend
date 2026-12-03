-- 0114: the Media Library (Geek-Social-v2/plans/media-library.md, 1a). Both tables are created empty: nothing made before this plan is
-- carried over.
--
-- geek_workspaces.media_libraries holds each workspace's library location: the folder as the person chose it, and the identity of the
-- drive it is on (macOS's Volume UUID, Windows' volume GUID), so another drive mounted at the same path is never written to. One row
-- per workspace, replaced when the person sets it again.
--
-- content_creator.media holds one row per file staged on the media server, of every kind: who made it (a person, or AI and the run it
-- came from), when the media server had the whole file (stored_at), its name in the library once the app has saved it there
-- (library_name with saved_to_library_at, both or neither), and when GeekAPI deleted the staged copy (staging_deleted_at), which is
-- only ever after it was stored and saved. The media server's own list keeps each file's size.

CREATE TABLE geek_workspaces.media_libraries (
    workspace_id uuid          PRIMARY KEY,
    location     varchar(1024) NOT NULL,
    volume_id    varchar(64)   NOT NULL,
    set_at       timestamptz   NOT NULL DEFAULT now(),
    CONSTRAINT fk_media_libraries_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT ck_media_libraries_location CHECK (length(btrim(location)) > 0),
    CONSTRAINT ck_media_libraries_volume_id CHECK (length(btrim(volume_id)) > 0)
);

CREATE TABLE content_creator.media (
    id                  uuid          PRIMARY KEY,
    workspace_id        uuid          NOT NULL,
    kind                varchar(16)   NOT NULL,
    origin              varchar(16)   NOT NULL,
    run_id              uuid          NULL,
    name                varchar(255)  NOT NULL,
    content_type        varchar(127)  NOT NULL,
    recorded_at         timestamptz   NOT NULL DEFAULT now(),
    stored_at           timestamptz   NULL,
    library_name        varchar(1024) NULL,
    saved_to_library_at timestamptz   NULL,
    staging_deleted_at  timestamptz   NULL,
    CONSTRAINT fk_media_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT fk_media_run
        FOREIGN KEY (workspace_id, run_id)
        REFERENCES content_creator.agent_runs (workspace_id, id) ON DELETE SET NULL (run_id),
    CONSTRAINT ck_media_kind CHECK (kind IN ('video', 'image', 'pdf')),
    CONSTRAINT ck_media_origin CHECK (origin IN ('person', 'ai')),
    CONSTRAINT ck_media_person_has_no_run CHECK (origin = 'ai' OR run_id IS NULL),
    CONSTRAINT ck_media_name CHECK (length(btrim(name)) > 0),
    CONSTRAINT ck_media_content_type CHECK (length(btrim(content_type)) > 0),
    CONSTRAINT ck_media_library_name CHECK (library_name IS NULL OR length(btrim(library_name)) > 0),
    CONSTRAINT ck_media_saved CHECK ((library_name IS NULL) = (saved_to_library_at IS NULL)),
    CONSTRAINT ck_media_staging_deleted CHECK (
        staging_deleted_at IS NULL OR (stored_at IS NOT NULL AND saved_to_library_at IS NOT NULL))
);

CREATE INDEX ix_media_unsaved
    ON content_creator.media (workspace_id, stored_at)
    WHERE stored_at IS NOT NULL AND saved_to_library_at IS NULL;
CREATE INDEX ix_media_saved_on_staging
    ON content_creator.media (saved_to_library_at)
    WHERE saved_to_library_at IS NOT NULL AND staging_deleted_at IS NULL;
CREATE INDEX ix_media_run
    ON content_creator.media (workspace_id, run_id)
    WHERE run_id IS NOT NULL;
