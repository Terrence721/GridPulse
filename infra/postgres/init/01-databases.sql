-- Pre-create the three databases the .NET services' EF Migrate() targets.
-- The Postgres image only auto-creates POSTGRES_DB (here "postgres"); the
-- service connection strings (Host=postgres;...;Database=<db>) need these to
-- exist before `Database.Migrate()` runs at service startup. This file runs
-- once on first initialisation of a fresh postgres data volume.
--
-- The `postgres` superuser owns them (created by the same session), which is
-- the username the service connection strings use, so no extra GRANT is
-- needed. Re-running on an existing volume is a no-op (CREATE DATABASE IF
-- NOT EXISTS is not supported by psql, so this file only runs on init).

CREATE DATABASE gridpulsedb;
CREATE DATABASE accountsdb;
CREATE DATABASE gridoperationsdb;
