-- 0106: A proposal link is the 256-bit token a guest opens at /p/[token].
--
-- The raw token is not stored. token_hash is its SHA-256. Revoke sets revoked_at.
-- The link is bound to one proposal version. A superseded version cannot be accepted.
-- xmin stays the booking row version and is not a column.

CREATE TABLE IF NOT EXISTS geek_catering.proposal_links (
    id                    uuid PRIMARY KEY,
    proposal_version_id   uuid NOT NULL REFERENCES geek_catering.proposal_versions (id),
    token_hash            bytea NOT NULL UNIQUE,
    revoked_at            timestamptz NULL,
    created_at            timestamptz NOT NULL DEFAULT now()
);
