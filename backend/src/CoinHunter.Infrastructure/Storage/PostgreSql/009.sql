CREATE TABLE coinhunter_operations.tournament_home_banner (
    singleton boolean PRIMARY KEY CHECK (singleton),
    tournament_id uuid NOT NULL REFERENCES coinhunter_operations.tournaments(id),
    payload jsonb NOT NULL
);
