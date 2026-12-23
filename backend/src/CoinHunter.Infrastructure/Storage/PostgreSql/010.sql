CREATE TABLE coinhunter_operations.tournament_submission_aliases (
    tournament_id uuid NOT NULL REFERENCES coinhunter_operations.tournaments(id),
    user_id uuid NOT NULL,
    request_id uuid NOT NULL,
    submission_id uuid NOT NULL,
    PRIMARY KEY (tournament_id, user_id, request_id)
);

-- Keep one immutable receipt per accepted submission; move only retry IDs.
WITH receipts AS (
    SELECT t.id, r.value, row_number() OVER (
        PARTITION BY t.id, r.value->>'userId', r.value->'submission'->>'id' ORDER BY r.ordinality
    ) AS occurrence
    FROM coinhunter_operations.tournaments t
    CROSS JOIN LATERAL jsonb_array_elements(CASE WHEN jsonb_typeof(t.payload->'submissionReceipts') = 'array'
        THEN t.payload->'submissionReceipts' ELSE '[]'::jsonb END) WITH ORDINALITY AS r(value, ordinality)
)
INSERT INTO coinhunter_operations.tournament_submission_aliases(tournament_id,user_id,request_id,submission_id)
SELECT id, (value->>'userId')::uuid, (value->>'requestId')::uuid, (value->'submission'->>'id')::uuid
FROM receipts WHERE occurrence > 1;

UPDATE coinhunter_operations.tournaments t
SET payload = jsonb_set(t.payload, '{submissionReceipts}', (
    SELECT COALESCE(jsonb_agg(value ORDER BY ordinality), '[]'::jsonb)
    FROM (
        SELECT DISTINCT ON (r.value->>'userId', r.value->'submission'->>'id') r.value, r.ordinality
        FROM jsonb_array_elements(t.payload->'submissionReceipts') WITH ORDINALITY AS r(value, ordinality)
        ORDER BY r.value->>'userId', r.value->'submission'->>'id', r.ordinality
    ) canonical
))
WHERE jsonb_typeof(t.payload->'submissionReceipts') = 'array';
