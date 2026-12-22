-- 0144: Direct Messages (DMs) support on unified geek_publishing social inbox.
-- Additive and idempotent: all existing comment threads default cleanly to channel_type = 'comment'.

-- ----- Inbox threads: channel metadata, participant IDs, 24h Meta reply window, unread count -----

ALTER TABLE geek_publishing.inbox_threads
    ADD COLUMN IF NOT EXISTS channel_type                varchar(16)  NOT NULL DEFAULT 'comment',
    ADD COLUMN IF NOT EXISTS participant_external_id     varchar(255) NULL,
    ADD COLUMN IF NOT EXISTS participant_display_name    varchar(255) NULL,
    ADD COLUMN IF NOT EXISTS messaging_window_expires_at timestamptz  NULL,
    ADD COLUMN IF NOT EXISTS last_inbound_at             timestamptz  NULL,
    ADD COLUMN IF NOT EXISTS unread_count                integer      NOT NULL DEFAULT 0;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint WHERE conname = 'ck_inbox_threads_channel_type'
    ) THEN
        ALTER TABLE geek_publishing.inbox_threads
            ADD CONSTRAINT ck_inbox_threads_channel_type
            CHECK (channel_type IN ('comment', 'dm'));
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint WHERE conname = 'ck_inbox_threads_unread_nonnegative'
    ) THEN
        ALTER TABLE geek_publishing.inbox_threads
            ADD CONSTRAINT ck_inbox_threads_unread_nonnegative
            CHECK (unread_count >= 0);
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS ix_inbox_threads_workspace_channel
    ON geek_publishing.inbox_threads (workspace_id, channel_type, status, last_message_at DESC);

-- ----- Inbox messages: message kind, attachments metadata, delivery & read tracking -----

ALTER TABLE geek_publishing.inbox_messages
    ADD COLUMN IF NOT EXISTS message_kind     varchar(16) NOT NULL DEFAULT 'text',
    ADD COLUMN IF NOT EXISTS attachments_json jsonb       NOT NULL DEFAULT '[]'::jsonb,
    ADD COLUMN IF NOT EXISTS delivery_status  varchar(16) NULL,
    ADD COLUMN IF NOT EXISTS read_at          timestamptz NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint WHERE conname = 'ck_inbox_messages_kind'
    ) THEN
        ALTER TABLE geek_publishing.inbox_messages
            ADD CONSTRAINT ck_inbox_messages_kind
            CHECK (message_kind IN ('text', 'attachment', 'reaction', 'unsupported'));
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint WHERE conname = 'ck_inbox_messages_attachments_array'
    ) THEN
        ALTER TABLE geek_publishing.inbox_messages
            ADD CONSTRAINT ck_inbox_messages_attachments_array
            CHECK (jsonb_typeof(attachments_json) = 'array');
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint WHERE conname = 'ck_inbox_messages_delivery_status'
    ) THEN
        ALTER TABLE geek_publishing.inbox_messages
            ADD CONSTRAINT ck_inbox_messages_delivery_status
            CHECK (delivery_status IS NULL OR delivery_status IN ('sent', 'delivered', 'read', 'failed'));
    END IF;
END $$;
