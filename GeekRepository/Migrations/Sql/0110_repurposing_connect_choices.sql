-- 0110: the accounts a sign-in offered, held while the person chooses which to connect
-- (Geek-Social-v2/plans/multi-agent-repurposing-and-uploader.md, Step 6 "Connecting").
-- This was written as 0107; 0106 to 0108 were taken by the catering scripts first.
--
--   * A Facebook or LinkedIn login can administer many Pages. GeekAPI seals what the login offered (each Page's name, id and
--     tokens) into one ciphertext only GeekAPI opens, bound to the tenant and the platform, and keeps it here. The browser is
--     given only the row's id. Before this, the sealed offer travelled in a cookie, and a cookie holds about 4 KB: a login
--     offering more than about 3 LinkedIn Pages or 8 Facebook Pages could not be carried to the choice.
--   * A choice lapses 15 minutes after the sign-in. Every call that holds, reads or takes a choice first deletes the lapsed ones,
--     so the table empties itself without a timer; taking a choice deletes it, so a choice is made once.
--   * No row outlives an hour, and no sealed offer is longer than 1 MiB (well over a thousand Pages).
--
-- Idempotent: every object is created IF NOT EXISTS.

CREATE TABLE IF NOT EXISTS geek_repurposing.connect_choices (
    id                  uuid          PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id           uuid          NOT NULL REFERENCES geek_repurposing.tenants (id) ON DELETE CASCADE,
    platform            varchar(32)   NOT NULL,
    sealed_offers       text          NOT NULL,
    expires_at          timestamptz   NOT NULL,
    created_at          timestamptz   NOT NULL DEFAULT now(),

    CONSTRAINT ck_connect_choices_platform CHECK (
        platform IN ('youtube', 'facebook', 'instagram', 'linkedin_organization', 'linkedin_member')),
    CONSTRAINT ck_connect_choices_sealed_offers CHECK (length(sealed_offers) BETWEEN 1 AND 1048576),
    CONSTRAINT ck_connect_choices_expires_at CHECK (expires_at > created_at AND expires_at <= created_at + interval '1 hour')
);

-- Deleting the lapsed choices reads this.
CREATE INDEX IF NOT EXISTS ix_connect_choices_expires_at
    ON geek_repurposing.connect_choices (expires_at);
