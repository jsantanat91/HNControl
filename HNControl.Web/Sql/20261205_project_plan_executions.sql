CREATE TABLE IF NOT EXISTS "ProjectPlanExecutions" (
    "Id" uuid PRIMARY KEY,
    "ProjectId" uuid NOT NULL REFERENCES "Projects" ("Id") ON DELETE CASCADE,
    "OpenProjectId" bigint NOT NULL CHECK ("OpenProjectId" > 0),
    "WorkPackageId" bigint NOT NULL CHECK ("WorkPackageId" > 0),
    "Revision" integer NOT NULL CHECK ("Revision" > 0),
    "ActivityTitle" varchar(255) NOT NULL,
    "ActualStart" date,
    "ActualFinish" date,
    "RecordedAt" timestamp with time zone NOT NULL,
    "ActorUserId" varchar(64) NOT NULL,
    "Actor" varchar(256) NOT NULL,
    "Note" varchar(400) NOT NULL,
    CONSTRAINT "CK_ProjectPlanExecutions_ActualDates" CHECK ("ActualStart" <= "ActualFinish")
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectPlanExecutions_Scope_Revision"
    ON "ProjectPlanExecutions" ("ProjectId", "OpenProjectId", "WorkPackageId", "Revision");
