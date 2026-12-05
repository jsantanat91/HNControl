BEGIN;

CREATE TABLE IF NOT EXISTS public."ProjectReminderDispatches" (
    "Kind" varchar(16) NOT NULL,
    "SubjectId" uuid NOT NULL,
    "Phase" varchar(24) NOT NULL,
    "ProjectId" uuid NOT NULL REFERENCES public."Projects"("Id") ON DELETE RESTRICT,
    "AttemptedAt" timestamp with time zone NOT NULL,
    "SentAt" timestamp with time zone,
    PRIMARY KEY ("Kind", "SubjectId", "Phase")
);

CREATE INDEX IF NOT EXISTS "IX_ProjectReminderDispatches_ProjectId"
    ON public."ProjectReminderDispatches" ("ProjectId");

COMMIT;
