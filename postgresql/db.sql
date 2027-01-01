CREATE EXTENSION vector;

CREATE TYPE attempt_status AS ENUM (
    'ready',
	'assigned',
	'running',
	'succeeded',
	'failed',
	'cancelled'
);
CREATE TYPE failure_reason    AS ENUM ('timeout','oom','error','shutdown','crash');
CREATE TYPE resource_status   AS ENUM ('pending','available','failed','deleted');
CREATE TYPE io_direction      AS ENUM ('in','out');
CREATE TYPE resource_location AS ENUM ('s3', 'db');

CREATE TABLE pipeline_types (
	id   int  GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
	name text NOT NULL UNIQUE
);

CREATE TABLE job_types (
	id                int                PRIMARY KEY,
	name              text               NOT NULL UNIQUE,
	feature_means     double precision[],
	feature_stds      double precision[],
	feature_row_count int                NOT NULL DEFAULT 0
);

CREATE TABLE job_type_io (
	id          int               GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
	job_type_id int               NOT NULL REFERENCES job_types(id),
	direction   io_direction      NOT NULL,
	name        text              NOT NULL,
	location_id resource_location NOT NULL,
	is_list     boolean           NOT NULL DEFAULT false,
	UNIQUE (job_type_id, direction, name),
	CHECK (NOT is_list OR direction = 'in')
);

CREATE TABLE machines (
	id                 uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
	token_hash         bytea        NOT NULL UNIQUE,
	memory_capacity_mb int          CHECK (memory_capacity_mb > 0),
	cpu_capacity       numeric(5,2) CHECK (cpu_capacity > 0),
	last_seen_at       timestamptz
);

CREATE TABLE requests (
	id               uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
	pipeline_type_id int          NOT NULL REFERENCES pipeline_types(id),
	version          text         NOT NULL,
	email            text,
	created_at       timestamptz  NOT NULL DEFAULT now()
);

CREATE TABLE jobs (
	id          int   GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
	request_id  uuid  NOT NULL REFERENCES requests(id),
	name        text  NOT NULL,
	job_type_id int   NOT NULL REFERENCES job_types(id),
	params      jsonb NOT NULL,
	features      double precision[],
	feature_group text,
	normalized_features vector,
	UNIQUE (request_id, name)
);

CREATE TABLE job_attempts (
	id           int          GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
	job_id       int          NOT NULL REFERENCES jobs(id),
	status       attempt_status NOT NULL DEFAULT 'ready',
	expected_s      int,
	expected_mem_mb int,
	expected_cpu    numeric(5,2),
	limit_s         int          CHECK (limit_s > 0),
	limit_mem_mb    int          CHECK (limit_mem_mb > 0),
	limit_cpu       numeric(5,2) CHECK (limit_cpu > 0),
	machine_id   uuid         REFERENCES machines(id),
	progress     smallint     CHECK (progress BETWEEN 0 AND 100),
	peak_mem_mb  int,
	cpu_avg      double precision,
	error        text,
	failure_reason failure_reason,
	created_at   timestamptz  NOT NULL DEFAULT now(),
	assigned_at  timestamptz,
	started_at   timestamptz,
	finished_at  timestamptz,
	CHECK (status IN ('ready','cancelled')
		OR (machine_id IS NOT NULL AND assigned_at IS NOT NULL
			AND limit_s IS NOT NULL AND limit_mem_mb IS NOT NULL AND limit_cpu IS NOT NULL))
);

CREATE TABLE resources (
	id              uuid            PRIMARY KEY DEFAULT gen_random_uuid(),
	producer_job_id int             REFERENCES jobs(id),
	producer_io_id  int             REFERENCES job_type_io(id),
	produced_by     int             REFERENCES job_attempts(id),
	original_name   text,
	compressed      boolean         NOT NULL DEFAULT false,
	size_bytes      bigint          CHECK (size_bytes >= 0),
	sha256          bytea           CHECK (octet_length(sha256) = 32),
	status          resource_status NOT NULL DEFAULT 'pending',
	created_at      timestamptz     NOT NULL DEFAULT now(),
	UNIQUE (producer_job_id, producer_io_id),
	CHECK ((producer_job_id IS NULL) = (producer_io_id IS NULL)),
	CHECK (produced_by IS NULL OR producer_job_id IS NOT NULL)
);

CREATE TABLE resource_jsonb (
    id    uuid  PRIMARY KEY REFERENCES resources(id),
    value jsonb NOT NULL
);

CREATE TABLE job_inputs (
	job_id         int  NOT NULL REFERENCES jobs(id),
	job_type_io_id int  NOT NULL REFERENCES job_type_io(id),
	resource_id    uuid NOT NULL REFERENCES resources(id),
	PRIMARY KEY (job_id, job_type_io_id, resource_id)
);

CREATE VIEW machines_status AS
SELECT m.*,
    COALESCE(m.last_seen_at > now() - interval '2 minutes', false) AS alive,
	COALESCE(m.memory_capacity_mb, 0) - COALESCE(r.mem, 0)     AS free_memory_mb,
	COALESCE(m.cpu_capacity, 0)       - COALESCE(r.cpu, 0)     AS free_cpu
FROM machines m
LEFT JOIN (SELECT machine_id, SUM(limit_mem_mb) AS mem, SUM(limit_cpu) AS cpu
		FROM job_attempts
		WHERE status IN ('assigned','running')
		GROUP BY machine_id) r ON r.machine_id = m.id;


-- indexes

CREATE INDEX CONCURRENTLY job_attempts_job_id ON job_attempts (job_id, status);
CREATE INDEX CONCURRENTLY job_attempts_ready ON job_attempts (id) WHERE status = 'ready';
CREATE INDEX CONCURRENTLY job_attempts_machine_active ON job_attempts (machine_id) WHERE status IN ('assigned', 'running');
