CREATE INDEX algorithms_owner
    ON coinhunter_operations.algorithms (owner_id, id);

CREATE INDEX history_owner_played_at
    ON coinhunter_operations.history (owner_id, (payload->>'playedAt') DESC, id DESC);
