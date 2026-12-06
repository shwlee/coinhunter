CREATE TABLE coinhunter_operations.maps (
    id text PRIMARY KEY,
    draft_revision integer NOT NULL CHECK (draft_revision > 0),
    published_revision integer CHECK (published_revision > 0 AND published_revision <= draft_revision),
    enabled boolean NOT NULL CHECK (NOT enabled OR published_revision IS NOT NULL),
    sort_order integer NOT NULL
);

CREATE TABLE coinhunter_operations.map_revisions (
    map_id text NOT NULL REFERENCES coinhunter_operations.maps (id),
    revision integer NOT NULL CHECK (revision > 0),
    document jsonb NOT NULL CHECK (
        document->>'id' IS NOT DISTINCT FROM map_id AND document->>'revision' IS NOT DISTINCT FROM revision::text
    ),
    PRIMARY KEY (map_id, revision)
);

ALTER TABLE coinhunter_operations.maps
    ADD CONSTRAINT maps_draft_revision_fkey FOREIGN KEY (id, draft_revision)
        REFERENCES coinhunter_operations.map_revisions (map_id, revision) DEFERRABLE INITIALLY DEFERRED,
    ADD CONSTRAINT maps_published_revision_fkey FOREIGN KEY (id, published_revision)
        REFERENCES coinhunter_operations.map_revisions (map_id, revision) DEFERRABLE INITIALLY DEFERRED;

-- The order can contain bundled sample IDs, which have no row in maps.
CREATE TABLE coinhunter_operations.map_display_order (
    singleton boolean PRIMARY KEY CHECK (singleton),
    ids text[] NOT NULL
);
