CREATE TABLE IF NOT EXISTS public."EmployeeRecordDocuments" (
    "Id" uuid PRIMARY KEY,
    "EmployeeUserId" varchar(64) NOT NULL REFERENCES public."EmployeeProfiles"("UserId") ON DELETE RESTRICT,
    "Kind" integer NOT NULL CHECK ("Kind" BETWEEN 1 AND 7),
    "Version" integer NOT NULL CHECK ("Version">0),
    "WorkflowVersion" integer NOT NULL CHECK ("WorkflowVersion">0),
    "BlobId" uuid NOT NULL,
    "OriginalFileName" varchar(160) NOT NULL,
    "ContentType" varchar(60) NOT NULL CHECK ("ContentType" IN ('application/pdf','image/jpeg','image/png')),
    "FileBytes" bigint NOT NULL CHECK ("FileBytes">0 AND "FileBytes"<=26214400),
    "Sha256" varchar(64) NOT NULL CHECK (length("Sha256")=64),
    "Note" varchar(500) NOT NULL,
    "UploadedByUserId" varchar(64) NOT NULL,
    "UploadedByName" varchar(200) NOT NULL,
    "UploadedAt" timestamptz NOT NULL,
    "VerifiedAt" timestamptz,
    "VerifiedByUserId" varchar(64),
    "VerifiedByName" varchar(200),
    "ReplacedAt" timestamptz,
    "RevokedAt" timestamptz,
    "RevokedByUserId" varchar(64),
    "RevokedByName" varchar(200),
    "RevocationReason" varchar(500)
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_EmployeeRecordDocuments_EmployeeUserId_Kind_Version"
    ON public."EmployeeRecordDocuments" ("EmployeeUserId", "Kind", "Version");
CREATE UNIQUE INDEX IF NOT EXISTS "IX_EmployeeRecordDocuments_EmployeeUserId_Kind"
    ON public."EmployeeRecordDocuments" ("EmployeeUserId", "Kind")
    WHERE "ReplacedAt" IS NULL AND "RevokedAt" IS NULL;

CREATE TABLE IF NOT EXISTS public."EmployeeRecordEvents" (
    "Id" uuid PRIMARY KEY,
    "DocumentId" uuid NOT NULL REFERENCES public."EmployeeRecordDocuments"("Id") ON DELETE RESTRICT,
    "RelatedVersionId" uuid REFERENCES public."EmployeeRecordDocuments"("Id") ON DELETE RESTRICT,
    "Action" integer NOT NULL CHECK ("Action" BETWEEN 1 AND 6),
    "ActorUserId" varchar(64) NOT NULL,
    "ActorName" varchar(200) NOT NULL,
    "Note" varchar(500) NOT NULL,
    "CreatedAt" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_EmployeeRecordEvents_DocumentId_CreatedAt" ON public."EmployeeRecordEvents" ("DocumentId", "CreatedAt");
CREATE INDEX IF NOT EXISTS "IX_EmployeeRecordEvents_RelatedVersionId" ON public."EmployeeRecordEvents" ("RelatedVersionId");
