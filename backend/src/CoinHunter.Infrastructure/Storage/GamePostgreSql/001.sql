CREATE SCHEMA coinhunter_games;

CREATE TABLE coinhunter_games.schema_version (
    version integer PRIMARY KEY,
    checksum text NOT NULL,
    applied_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE coinhunter_games.executions (
    execution_id uuid PRIMARY KEY,
    request_id uuid NOT NULL UNIQUE,
    request_hash text NOT NULL,
    request jsonb NOT NULL,
    created_at timestamptz NOT NULL,
    state text NOT NULL CHECK (state IN ('accepted','prepared','running','finished','aborted','failed')),
    scope_kind text GENERATED ALWAYS AS (request->'scope'->>'kind') STORED NOT NULL,
    subject_id uuid GENERATED ALWAYS AS ((request->'scope'->>'subjectId')::uuid) STORED NOT NULL,
    mode text GENERATED ALWAYS AS (request->'options'->>'mode') STORED NOT NULL,
    map_id text GENERATED ALWAYS AS (request->'map'->>'id') STORED NOT NULL,
    map_revision integer GENERATED ALWAYS AS ((request->'map'->>'revision')::integer) STORED NOT NULL,
    started_event_ms double precision,
    finished_event_ms double precision,
    started_at timestamptz,
    ended_at timestamptz
);
CREATE INDEX game_executions_owner_idx ON coinhunter_games.executions (subject_id, created_at DESC);
CREATE INDEX game_executions_state_idx ON coinhunter_games.executions (state, created_at DESC);

CREATE TABLE coinhunter_games.execution_participants (
    execution_id uuid NOT NULL REFERENCES coinhunter_games.executions(execution_id),
    player_id integer NOT NULL CHECK (player_id BETWEEN 0 AND 3),
    run_id uuid NOT NULL,
    payload jsonb NOT NULL,
    language text GENERATED ALWAYS AS (payload->'participant'->>'language') STORED NOT NULL,
    source_key uuid GENERATED ALWAYS AS ((payload->'participant'->'source'->>'sourceKey')::uuid) STORED NOT NULL,
    start_slot integer GENERATED ALWAYS AS ((payload->'participant'->>'startSlot')::integer) STORED NOT NULL,
    role text GENERATED ALWAYS AS (payload->>'role') STORED,
    PRIMARY KEY (execution_id, player_id),
    UNIQUE (execution_id, run_id),
    UNIQUE (execution_id, player_id, run_id)
);
CREATE INDEX game_participants_source_idx ON coinhunter_games.execution_participants (source_key);

CREATE TABLE coinhunter_games.journal_checkpoints (
    execution_id uuid PRIMARY KEY REFERENCES coinhunter_games.executions(execution_id),
    last_seq bigint NOT NULL CHECK (last_seq >= 0)
);
CREATE TABLE coinhunter_games.journal_entries (
    execution_id uuid NOT NULL REFERENCES coinhunter_games.executions(execution_id),
    seq bigint NOT NULL CHECK (seq > 0),
    digest text NOT NULL CHECK (length(digest)=64),
    event_type text NOT NULL,
    PRIMARY KEY (execution_id, seq)
);

CREATE TABLE coinhunter_games.game_turns (
    execution_id uuid NOT NULL,
    player_id integer NOT NULL,
    turn integer NOT NULL CHECK (turn > 0),
    last_seq bigint NOT NULL,
    payload jsonb NOT NULL,
    call_id bigint GENERATED ALWAYS AS ((payload->>'callId')::bigint) STORED,
    state text GENERATED ALWAYS AS (payload->>'state') STORED NOT NULL,
    jump boolean GENERATED ALWAYS AS ((payload->>'jump')::boolean) STORED NOT NULL,
    position integer GENERATED ALWAYS AS ((payload->>'position')::integer) STORED NOT NULL,
    action_type text GENERATED ALWAYS AS (payload->>'actionType') STORED,
    destination integer GENERATED ALWAYS AS ((payload->>'destination')::integer) STORED,
    score_after integer GENERATED ALWAYS AS ((payload->>'scoreAfter')::integer) STORED,
    score_delta integer GENERATED ALWAYS AS ((payload->>'scoreDelta')::integer) STORED,
    started_ms double precision GENERATED ALWAYS AS ((payload->>'startedMs')::double precision) STORED,
    completed_ms double precision GENERATED ALWAYS AS ((payload->>'completedMs')::double precision) STORED,
    PRIMARY KEY (execution_id, player_id, turn),
    FOREIGN KEY (execution_id, player_id) REFERENCES coinhunter_games.execution_participants(execution_id, player_id),
    FOREIGN KEY (execution_id, last_seq) REFERENCES coinhunter_games.journal_entries(execution_id, seq)
);

CREATE TABLE coinhunter_games.move_calls (
    execution_id uuid NOT NULL,
    player_id integer NOT NULL,
    run_id uuid NOT NULL,
    call_id bigint NOT NULL CHECK (call_id > 0),
    turn integer NOT NULL CHECK (turn > 0),
    last_seq bigint NOT NULL,
    payload jsonb NOT NULL,
    instance_id uuid GENERATED ALWAYS AS ((payload->>'instanceId')::uuid) STORED,
    outcome text GENERATED ALWAYS AS (payload->>'outcome') STORED NOT NULL,
    invoked boolean GENERATED ALWAYS AS ((payload->>'invoked')::boolean) STORED,
    elapsed_ns bigint GENERATED ALWAYS AS ((payload->>'elapsedNs')::bigint) STORED,
    clock_frequency_hz bigint GENERATED ALWAYS AS ((payload->>'clockFrequencyHz')::bigint) STORED,
    execution_ms double precision GENERATED ALWAYS AS ((payload->>'executionMs')::double precision) STORED,
    dispatch_seq bigint GENERATED ALWAYS AS ((payload->>'dispatchSequence')::bigint) STORED NOT NULL,
    settlement_seq bigint GENERATED ALWAYS AS ((payload->>'settlementSequence')::bigint) STORED,
    late boolean GENERATED ALWAYS AS ((payload->>'late')::boolean) STORED NOT NULL,
    PRIMARY KEY (execution_id, run_id, call_id),
    UNIQUE (execution_id, player_id, turn),
    FOREIGN KEY (execution_id, player_id, run_id) REFERENCES coinhunter_games.execution_participants(execution_id, player_id, run_id),
    FOREIGN KEY (execution_id, player_id, turn) REFERENCES coinhunter_games.game_turns(execution_id, player_id, turn),
    FOREIGN KEY (execution_id, last_seq) REFERENCES coinhunter_games.journal_entries(execution_id, seq),
    CHECK (elapsed_ns IS NULL OR (invoked IS TRUE AND elapsed_ns BETWEEN 0 AND 9007199254740991)),
    CHECK (clock_frequency_hz IS NULL OR clock_frequency_hz > 0)
);
CREATE INDEX game_calls_player_idx ON coinhunter_games.move_calls (execution_id, player_id, call_id);

-- The outbox refers to an immutable result version, even if a later version is published.
CREATE TABLE coinhunter_games.execution_results (
    execution_id uuid NOT NULL REFERENCES coinhunter_games.executions(execution_id),
    result_version integer NOT NULL CHECK (result_version > 0),
    result jsonb NOT NULL,
    verification text NOT NULL CHECK (verification IN ('imported','verified')),
    finalized_at timestamptz NOT NULL,
    outcome text GENERATED ALWAYS AS (result->>'outcome') STORED NOT NULL,
    reason text GENERATED ALWAYS AS (result->>'reason') STORED NOT NULL,
    recording_status text GENERATED ALWAYS AS (result->'recording'->>'status') STORED NOT NULL,
    final_seq bigint GENERATED ALWAYS AS ((result->'recording'->>'durableThroughSeq')::bigint) STORED NOT NULL,
    PRIMARY KEY (execution_id, result_version)
);
CREATE TABLE coinhunter_games.participant_results (
    execution_id uuid NOT NULL,
    result_version integer NOT NULL,
    player_id integer NOT NULL,
    payload jsonb NOT NULL,
    score integer GENERATED ALWAYS AS ((payload->>'score')::integer) STORED NOT NULL,
    invoked bigint GENERATED ALWAYS AS ((payload->'timing'->>'invoked')::bigint) STORED,
    measured bigint GENERATED ALWAYS AS ((payload->'timing'->>'measured')::bigint) STORED,
    unknown bigint GENERATED ALWAYS AS ((payload->'timing'->>'unknown')::bigint) STORED,
    measured_ns bigint GENERATED ALWAYS AS ((payload->'timing'->>'measuredNs')::bigint) STORED,
    total_ns bigint GENERATED ALWAYS AS ((payload->'timing'->>'totalNs')::bigint) STORED,
    PRIMARY KEY (execution_id, result_version, player_id),
    FOREIGN KEY (execution_id, result_version) REFERENCES coinhunter_games.execution_results(execution_id, result_version),
    FOREIGN KEY (execution_id, player_id) REFERENCES coinhunter_games.execution_participants(execution_id, player_id),
    CHECK (score >= 0),
    CHECK (total_ns IS NULL OR (unknown = 0 AND invoked = measured AND total_ns = measured_ns))
);
CREATE TABLE coinhunter_games.result_outbox (
    execution_id uuid NOT NULL,
    result_version integer NOT NULL,
    notification_id uuid NOT NULL UNIQUE,
    created_at timestamptz NOT NULL,
    delivered_at timestamptz,
    PRIMARY KEY (execution_id, result_version),
    FOREIGN KEY (execution_id, result_version) REFERENCES coinhunter_games.execution_results(execution_id, result_version)
);
