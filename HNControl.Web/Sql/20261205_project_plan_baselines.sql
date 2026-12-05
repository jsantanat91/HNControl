CREATE TABLE IF NOT EXISTS "ProjectPlanBaselines" (
    "Id" uuid PRIMARY KEY,
    "ProjectId" uuid NOT NULL REFERENCES "Projects" ("Id") ON DELETE CASCADE,
    "OpenProjectId" bigint NOT NULL CHECK ("OpenProjectId" > 0),
    "Revision" integer NOT NULL CHECK ("Revision" > 0),
    "CapturedAt" timestamp with time zone NOT NULL,
    "ActorUserId" varchar(64) NOT NULL,
    "Actor" varchar(256) NOT NULL,
    "Reason" varchar(400) NOT NULL,
    "ActivitiesJson" text NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProjectPlanBaselines_ProjectId_Revision"
    ON "ProjectPlanBaselines" ("ProjectId", "Revision");
