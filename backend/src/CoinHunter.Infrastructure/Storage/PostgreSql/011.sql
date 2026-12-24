CREATE TABLE coinhunter_operations.tournament_submission_history (
    tournament_id uuid NOT NULL REFERENCES coinhunter_operations.tournaments(id),
    user_id uuid NOT NULL,
    request_id uuid NOT NULL,
    submission_id uuid NOT NULL,
    payload jsonb NOT NULL,
    PRIMARY KEY (tournament_id, user_id, request_id),
    UNIQUE (tournament_id, user_id, submission_id)
);

INSERT INTO coinhunter_operations.tournament_submission_history(tournament_id,user_id,request_id,submission_id,payload)
SELECT t.id, (r.value->>'userId')::uuid, (r.value->>'requestId')::uuid,
    (r.value->'submission'->>'id')::uuid, r.value
FROM coinhunter_operations.tournaments t
CROSS JOIN LATERAL jsonb_array_elements(CASE WHEN jsonb_typeof(t.payload->'submissionReceipts')='array'
    THEN t.payload->'submissionReceipts' ELSE '[]'::jsonb END) AS r(value);

ALTER TABLE coinhunter_operations.tournament_submission_aliases ADD FOREIGN KEY (tournament_id,user_id,submission_id)
    REFERENCES coinhunter_operations.tournament_submission_history(tournament_id,user_id,submission_id);

UPDATE coinhunter_operations.tournaments t
SET payload = jsonb_set(jsonb_set(t.payload, '{lastSubmissionOrder}', to_jsonb(GREATEST(
    COALESCE((t.payload->>'lastSubmissionOrder')::bigint,0),
    COALESCE((SELECT max((h.payload->'submission'->>'submissionOrder')::bigint)
        FROM coinhunter_operations.tournament_submission_history h WHERE h.tournament_id=t.id),0)
))), '{submissionReceipts}', (
    SELECT COALESCE(jsonb_agg(h.payload ORDER BY (h.payload->'submission'->>'submissionOrder')::bigint),'[]'::jsonb)
    FROM coinhunter_operations.tournament_submission_history h
    WHERE h.tournament_id=t.id AND EXISTS (
        SELECT FROM jsonb_array_elements(CASE WHEN jsonb_typeof(t.payload->'plan'->'submissions')='array'
            THEN t.payload->'plan'->'submissions' ELSE '[]'::jsonb END) AS s(value)
        WHERE s.value->>'id'=h.submission_id::text
    )
))
WHERE jsonb_typeof(t.payload->'submissionReceipts')='array';
