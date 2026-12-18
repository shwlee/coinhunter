CREATE UNIQUE INDEX algorithms_active_publication_id
    ON coinhunter_operations.algorithms ((payload->'publication'->>'id'))
    WHERE payload->>'deletedAt' IS NULL AND payload->'publication'->>'id' IS NOT NULL;
