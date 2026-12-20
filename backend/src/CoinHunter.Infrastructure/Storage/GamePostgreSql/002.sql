-- Historical executions have no recorded host profile or random seed.
ALTER TABLE coinhunter_games.executions ADD COLUMN environment jsonb;
ALTER TABLE coinhunter_games.executions ADD COLUMN random_seed text;
ALTER TABLE coinhunter_games.execution_participants
    ADD COLUMN artifact_id uuid GENERATED ALWAYS AS ((payload->'artifact'->>'artifactId')::uuid) STORED;

-- A synchronous transport rejection has a call identity and terminal event
-- even if the dispatch event itself was never emitted.
ALTER TABLE coinhunter_games.move_calls ALTER COLUMN dispatch_seq DROP NOT NULL;
ALTER TABLE coinhunter_games.move_calls ADD CONSTRAINT game_calls_dispatch_or_settlement
    CHECK (dispatch_seq IS NOT NULL OR settlement_seq IS NOT NULL);
