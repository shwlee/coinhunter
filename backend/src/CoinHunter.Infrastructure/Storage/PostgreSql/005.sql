CREATE INDEX algorithms_active_owner_ordinal
    ON coinhunter_operations.algorithms (owner_id, ordinal)
    WHERE payload->>'deletedAt' IS NULL;
