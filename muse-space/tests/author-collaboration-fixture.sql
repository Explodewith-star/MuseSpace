-- Installed only in an isolated AUTHOR-01A fixture.
CREATE TABLE ms_author_collaboration_grants (
    id uuid PRIMARY KEY,
    owner_id uuid NOT NULL,
    project_id uuid NOT NULL,
    outline_id uuid NOT NULL,
    outline_updated_at timestamptz NOT NULL,
    chapter_id uuid NOT NULL,
    chapter_version bigint NOT NULL CHECK (chapter_version > 0),
    previous_chapter_id uuid NOT NULL,
    previous_version bigint NOT NULL CHECK (previous_version > 0),
    previous_selection_id uuid NOT NULL,
    previous_sha text NOT NULL CHECK (previous_sha ~ '^[0-9a-f]{64}$'),
    source_ids uuid[] NOT NULL CHECK (cardinality(source_ids) BETWEEN 1 AND 24 AND array_position(source_ids,NULL) IS NULL),
    source_versions integer[] NOT NULL CHECK (cardinality(source_versions)=cardinality(source_ids) AND array_position(source_versions,NULL) IS NULL),
    source_sha256 text[] NOT NULL CHECK (cardinality(source_sha256)=cardinality(source_ids) AND array_position(source_sha256,NULL) IS NULL),
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz,
    UNIQUE (id, chapter_id)
);

CREATE UNIQUE INDEX author_collaboration_active_grant
    ON ms_author_collaboration_grants(chapter_id) WHERE revoked_at IS NULL;

CREATE TABLE ms_author_collaboration_versions (
    id uuid PRIMARY KEY,
    grant_id uuid NOT NULL,
    chapter_id uuid NOT NULL,
    request_id uuid NOT NULL,
    revision integer NOT NULL CHECK (revision > 0),
    parent_id uuid,
    origin text NOT NULL CHECK (origin IN ('author', 'agent-assisted')),
    content text NOT NULL CHECK (octet_length(content) BETWEEN 1 AND 65536),
    content_sha text NOT NULL CHECK (content_sha ~ '^[0-9a-f]{64}$'),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (chapter_id, request_id),
    UNIQUE (grant_id, id),
    UNIQUE (grant_id, revision),
    FOREIGN KEY (grant_id, chapter_id) REFERENCES ms_author_collaboration_grants(id, chapter_id),
    FOREIGN KEY (grant_id, parent_id) REFERENCES ms_author_collaboration_versions(grant_id, id),
    CHECK ((revision = 1) = (parent_id IS NULL))
);
