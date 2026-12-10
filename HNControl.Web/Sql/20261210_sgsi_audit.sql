CREATE TABLE IF NOT EXISTS public."SgsiAuditEvents" (
    "Id" uuid PRIMARY KEY,
    "At" timestamptz NOT NULL,
    "ActorId" varchar(64) NOT NULL,
    "Source" varchar(50) NOT NULL,
    "Action" varchar(70) NOT NULL,
    "SubjectId" varchar(80) NOT NULL,
    "TraceId" varchar(100) NOT NULL,
    "Succeeded" boolean NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_SgsiAuditEvents_At_Id" ON public."SgsiAuditEvents" ("At", "Id");
CREATE INDEX IF NOT EXISTS "IX_SgsiAuditEvents_Action_SubjectId_At"
    ON public."SgsiAuditEvents" ("Action", "SubjectId", "At");
