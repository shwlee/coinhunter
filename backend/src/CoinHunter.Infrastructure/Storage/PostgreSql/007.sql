CREATE TABLE coinhunter_operations.tournaments (
    id uuid PRIMARY KEY,
    revision bigint NOT NULL CHECK (revision > 0),
    payload jsonb NOT NULL
);
-- Physical execution IDs are globally unique even across different tournaments.
CREATE TABLE coinhunter_operations.tournament_execution_refs (
    execution_id uuid PRIMARY KEY,
    tournament_id uuid NOT NULL REFERENCES coinhunter_operations.tournaments(id),
    fixture_id uuid NOT NULL,
    attempt_number integer NOT NULL CHECK (attempt_number > 0),
    purpose text NOT NULL CHECK (purpose IN ('official','test')),
    state text NOT NULL,
    reserved_at timestamptz NOT NULL,
    retry_after timestamptz,
    UNIQUE (tournament_id, fixture_id, attempt_number)
);
CREATE INDEX tournament_pending_executions ON coinhunter_operations.tournament_execution_refs
    (retry_after, reserved_at, execution_id)
    WHERE state IN ('reserved','prepared','running','awaiting-records','cancelling');
CREATE TABLE coinhunter_operations.tournament_notice_receipts (
    notification_id uuid PRIMARY KEY,
    execution_id uuid NOT NULL REFERENCES coinhunter_operations.tournament_execution_refs(execution_id),
    result_version integer NOT NULL CHECK (result_version > 0),
    disposition text NOT NULL,
    UNIQUE (execution_id, result_version)
);
