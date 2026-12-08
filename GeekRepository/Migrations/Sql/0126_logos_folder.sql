-- 0126: the folder of the Media Library the workspace's logos are kept in (geek_workspaces.media_libraries.logos_folder).
--
-- Jeff, 8 Dec 2026: "Change how the logo folder is chosen". The site looked for a folder named Logos at the top of the library, and
-- Jeff keeps his logos in Images/Logos, so it found none. He now chooses the folder in Media Library settings, as he chose the
-- library's own; this keeps it, as a path inside the library ("Images/Logos"). Null until it is chosen. The logo chooser lists that
-- folder, and each account's logo files are written into it (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phases D and E).

ALTER TABLE geek_workspaces.media_libraries ADD COLUMN IF NOT EXISTS logos_folder varchar(1024) NULL;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_media_libraries_logos_folder') THEN
        ALTER TABLE geek_workspaces.media_libraries
            ADD CONSTRAINT ck_media_libraries_logos_folder CHECK (logos_folder IS NULL OR length(btrim(logos_folder)) > 0);
    END IF;
END $$;
