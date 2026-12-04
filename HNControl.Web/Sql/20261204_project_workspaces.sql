BEGIN;

CREATE TABLE IF NOT EXISTS public."ProjectWorkspaces" (
    "ProjectId" uuid PRIMARY KEY REFERENCES public."Projects" ("Id") ON DELETE RESTRICT,
    "Revision" integer NOT NULL DEFAULT 0,
    "Charter" character varying(6400) NOT NULL DEFAULT '',
    "SuccessCriteria" character varying(2000) NOT NULL DEFAULT '',
    "StakeholdersJson" text NOT NULL DEFAULT '[]',
    "MilestonesJson" text NOT NULL DEFAULT '[]',
    "OpenProjectId" bigint,
    "NextcloudFolderId" bigint,
    "GoLiveJson" text NOT NULL DEFAULT '{}',
    "GoLiveAt" timestamp with time zone,
    "GoLiveBy" character varying(256) NOT NULL DEFAULT '',
    "UpdatedAt" timestamp with time zone NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS public."ProjectWorkspaceEvents" (
    "Id" uuid PRIMARY KEY,
    "ProjectId" uuid NOT NULL REFERENCES public."Projects" ("Id") ON DELETE RESTRICT,
    "Actor" character varying(256) NOT NULL,
    "Action" character varying(240) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL
);

CREATE INDEX IF NOT EXISTS "IX_ProjectWorkspaceEvents_ProjectId_CreatedAt"
    ON public."ProjectWorkspaceEvents" ("ProjectId", "CreatedAt");

COMMIT;
