DROP INDEX coinhunter_operations.history_owner_played_at;

CREATE INDEX history_owner_played_at
    ON coinhunter_operations.history (
        owner_id, (COALESCE(payload->>'playedAt', '') COLLATE "C") DESC, id COLLATE "C" DESC
    );
