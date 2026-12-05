CREATE SCHEMA IF NOT EXISTS coinhunter_operations;

CREATE TABLE IF NOT EXISTS coinhunter_operations.schema_version (
    version integer PRIMARY KEY CHECK (version > 0)
);

CREATE TABLE IF NOT EXISTS coinhunter_operations.users (
    id text PRIMARY KEY,
    ordinal bigint GENERATED ALWAYS AS IDENTITY,
    payload jsonb NOT NULL
);

CREATE TABLE IF NOT EXISTS coinhunter_operations.identities (
    id text PRIMARY KEY,
    ordinal bigint GENERATED ALWAYS AS IDENTITY,
    payload jsonb NOT NULL,
    user_id text GENERATED ALWAYS AS (payload->>'userId') STORED NOT NULL
        REFERENCES coinhunter_operations.users(id)
);

CREATE TABLE IF NOT EXISTS coinhunter_operations.algorithms (
    id text PRIMARY KEY,
    ordinal bigint GENERATED ALWAYS AS IDENTITY,
    payload jsonb NOT NULL,
    owner_id text GENERATED ALWAYS AS (payload->>'ownerId') STORED NOT NULL
        REFERENCES coinhunter_operations.users(id)
);

CREATE TABLE IF NOT EXISTS coinhunter_operations.matches (
    id text PRIMARY KEY,
    ordinal bigint GENERATED ALWAYS AS IDENTITY,
    -- The execution service compares the serialized request on retries.
    payload json NOT NULL
);

CREATE TABLE IF NOT EXISTS coinhunter_operations.history (
    id text PRIMARY KEY,
    ordinal bigint GENERATED ALWAYS AS IDENTITY,
    payload jsonb NOT NULL,
    owner_id text GENERATED ALWAYS AS (payload->>'ownerId') STORED NOT NULL
        REFERENCES coinhunter_operations.users(id)
);

CREATE UNIQUE INDEX IF NOT EXISTS identities_provider_per_user
    ON coinhunter_operations.identities (user_id, (payload->>'provider'));
CREATE UNIQUE INDEX IF NOT EXISTS matches_request
    ON coinhunter_operations.matches ((payload->>'owner'), (payload->>'requestKey'));
CREATE INDEX IF NOT EXISTS matches_pending
    ON coinhunter_operations.matches (ordinal)
    WHERE payload->>'completed' IS DISTINCT FROM 'true' OR payload->>'acknowledged' IS DISTINCT FROM 'true';

INSERT INTO coinhunter_operations.schema_version(version) VALUES (1) ON CONFLICT DO NOTHING;
