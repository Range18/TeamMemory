CREATE TABLE IF NOT EXISTS users (
    telegram_id bigint PRIMARY KEY CHECK(telegram_id > 0),
    created_at_utc timestamptz NOT NULL,
    last_seen_at_utc timestamptz NOT NULL
);
CREATE TABLE IF NOT EXISTS group_managers (
    chat_id bigint NOT NULL REFERENCES groups(chat_id) ON DELETE CASCADE,
    manager_telegram_id bigint NOT NULL,
    connected_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_group_managers PRIMARY KEY(chat_id,manager_telegram_id)
);
INSERT INTO users(telegram_id,created_at_utc,last_seen_at_utc)
SELECT manager_telegram_id,min(connected_at_utc),max(connected_at_utc)
FROM group_managers GROUP BY manager_telegram_id
ON CONFLICT(telegram_id) DO NOTHING;
CREATE INDEX IF NOT EXISTS ix_group_managers_manager_telegram_id ON group_managers(manager_telegram_id);
DO $upgrade$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='group_managers'::regclass AND conname='fk_group_managers_users') THEN
        ALTER TABLE group_managers ADD CONSTRAINT fk_group_managers_users
            FOREIGN KEY(manager_telegram_id) REFERENCES users(telegram_id) ON DELETE RESTRICT;
    END IF;
END $upgrade$;
