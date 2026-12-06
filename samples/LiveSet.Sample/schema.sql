-- Schema and seed data for the LiveSet sample. The AppHost copies this into
-- Postgres's init directory. It runs once, when the data volume is created.
CREATE TABLE projects (
    id   uuid PRIMARY KEY,
    name text NOT NULL
);

CREATE TABLE todos (
    id         uuid PRIMARY KEY,
    owner_id   text NOT NULL,
    project_id uuid REFERENCES projects (id) ON DELETE SET NULL,
    title      text NOT NULL,
    done       boolean NOT NULL DEFAULT false,
    created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX todos_owner_id ON todos (owner_id);

INSERT INTO projects (id, name) VALUES
    ('00000000-0000-0000-0000-00000000a001', 'Website relaunch'),
    ('00000000-0000-0000-0000-00000000a002', 'Mobile app'),
    ('00000000-0000-0000-0000-00000000a003', 'Hiring');

INSERT INTO todos (id, owner_id, project_id, title, done, created_at) VALUES
    ('00000000-0000-0000-0000-0000000a1ce1', 'alice', '00000000-0000-0000-0000-00000000a001', 'Alice: draft the landing page copy', false, now() - interval '4 hours'),
    ('00000000-0000-0000-0000-0000000a1ce2', 'alice', '00000000-0000-0000-0000-00000000a001', 'Alice: pick a hero image', true, now() - interval '3 hours'),
    ('00000000-0000-0000-0000-0000000a1ce3', 'alice', '00000000-0000-0000-0000-00000000a002', 'Alice: review push notification spec', false, now() - interval '2 hours'),
    ('00000000-0000-0000-0000-0000000a1ce4', 'alice', NULL, 'Alice: book dentist appointment', false, now() - interval '1 hour'),
    ('00000000-0000-0000-0000-0000000b0b01', 'bob', '00000000-0000-0000-0000-00000000a002', 'Bob: fix login crash on Android', false, now() - interval '5 hours'),
    ('00000000-0000-0000-0000-0000000b0b02', 'bob', '00000000-0000-0000-0000-00000000a003', 'Bob: schedule interviews', false, now() - interval '2 hours'),
    ('00000000-0000-0000-0000-0000000b0b03', 'bob', '00000000-0000-0000-0000-00000000a003', 'Bob: write the job post', true, now() - interval '1 hour');
