ALTER TABLE coinhunter_operations.tournament_execution_refs
    ADD COLUMN finalization_pending boolean NOT NULL DEFAULT false;

-- v7 terminal attempts still need a recoverable execution acknowledgement
-- and removal of the temporary exchange copies.
UPDATE coinhunter_operations.tournament_execution_refs r
SET finalization_pending = true
FROM coinhunter_operations.tournaments t
WHERE t.id = r.tournament_id
    AND r.state IN ('accepted','invalid','needs-review','test-finished')
    AND EXISTS (
        SELECT FROM jsonb_array_elements(t.payload->'attempts') AS a
        WHERE a->>'executionId' = r.execution_id::text
            AND a->>'cleanupConfirmed' = 'true'
            AND a->>'finalizationComplete' IS DISTINCT FROM 'true'
    );

CREATE INDEX tournament_pending_finalization ON coinhunter_operations.tournament_execution_refs
    (retry_after, reserved_at, execution_id) WHERE finalization_pending;
