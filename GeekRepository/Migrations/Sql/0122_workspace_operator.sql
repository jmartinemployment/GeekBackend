-- 0122: whose workspace is an operator's (geek_workspaces.workspaces.operator_since).
--
-- Who sees Jeff's Content Creator projects was GeekAPI's sealed setting REPURPOSING_RAG_OWNER_USER_ID, which nobody could read
-- back (Jeff, 7 Dec 2026: "use Geek-OAuth and get rid of this hard-coded bullshit"). It is now GeekOAuth's operator role, managed on
-- GeekOAuth's admin screen. A request reads the role from its token. The run worker and the demo copy have no token, so GeekAPI
-- records it here on every read of the person's workspace: operator_since is when the workspace was first seen with the role, and
-- null when its person does not hold it.

ALTER TABLE geek_workspaces.workspaces ADD COLUMN IF NOT EXISTS operator_since timestamptz NULL;
