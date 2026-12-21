ALTER TABLE coinhunter_games.executions ADD COLUMN ingestion jsonb;
ALTER TABLE coinhunter_games.executions ADD CONSTRAINT game_ingestion_status_check
    CHECK (ingestion IS NULL OR (jsonb_typeof(ingestion) = 'object' AND ingestion ? 'status' AND
        ingestion->>'status' IN ('pending','retrying','recording-error','recording-unverified','complete')));
CREATE INDEX game_outbox_pending_idx ON coinhunter_games.result_outbox (created_at, notification_id)
    WHERE delivered_at IS NULL;
