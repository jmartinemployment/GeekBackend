-- 0117: the demo's data (Geek-Social-v2/plans/screens.md, "The demo's data", item 4).
--
-- The demo account (demo@geekatyourspot.com) owns its own copy of the RAG owner's data: Content Creator projects with their briefs and
-- long-form pages, the CTA library, and one demo connection per connected account. GeekAPI makes the copy the first time the demo reads
-- its workspace, one step after another, each step skipping what it already copied. geek_workspaces.workspaces.demo_filled_at records
-- when the last step was done, so the copy is never made again. Null until then: a copy that failed partway leaves it null, and the
-- next read finishes it. Nothing clears it.
--
-- Only the demo account's workspace is ever filled, so a time is held only where demo is true; nothing unmarks demo, so the check holds
-- for good once it holds. Every row already stored has no time and meets it.
--
-- A changed check is dropped and added again, as 0115 does; the runner applies this script once, in one transaction, so the drop and
-- the add land together.

ALTER TABLE geek_workspaces.workspaces ADD COLUMN IF NOT EXISTS demo_filled_at timestamptz NULL;

ALTER TABLE geek_workspaces.workspaces DROP CONSTRAINT IF EXISTS ck_workspaces_demo_filled_at;
ALTER TABLE geek_workspaces.workspaces
    ADD CONSTRAINT ck_workspaces_demo_filled_at CHECK (demo_filled_at IS NULL OR demo);
