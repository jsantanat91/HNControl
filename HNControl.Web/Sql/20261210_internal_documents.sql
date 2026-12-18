CREATE TABLE IF NOT EXISTS public."InternalDocuments" (
    "Id" uuid PRIMARY KEY,
    "Library" integer NOT NULL CHECK ("Library" BETWEEN 1 AND 4),
    "RevisionNumber" integer NOT NULL CHECK ("RevisionNumber" > 0),
    "WorkflowVersion" integer NOT NULL CHECK ("WorkflowVersion" > 0),
    "PublishedRevisionNumber" integer CHECK ("PublishedRevisionNumber" BETWEEN 1 AND "RevisionNumber"),
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "ArchivedAt" timestamp with time zone
);
CREATE INDEX IF NOT EXISTS "IX_InternalDocuments_Library_ArchivedAt_UpdatedAt"
    ON public."InternalDocuments" ("Library", "ArchivedAt", "UpdatedAt");

CREATE TABLE IF NOT EXISTS public."InternalDocumentRevisions" (
    "Id" uuid PRIMARY KEY,
    "DocumentId" uuid NOT NULL REFERENCES public."InternalDocuments"("Id") ON DELETE RESTRICT,
    "Number" integer NOT NULL CHECK ("Number" > 0),
    "Title" varchar(180) NOT NULL,
    "Kind" integer NOT NULL CHECK ("Kind" BETWEEN 1 AND 5),
    "Tags" varchar(360) NOT NULL,
    "OwnerUserId" varchar(256) NOT NULL,
    "OwnerName" varchar(200) NOT NULL,
    "ChangeNote" varchar(1000) NOT NULL,
    "BlobId" uuid NOT NULL,
    "FileName" varchar(160) NOT NULL,
    "FileBytes" bigint NOT NULL CHECK ("FileBytes" BETWEEN 1 AND 26214400),
    "Sha256" varchar(64) NOT NULL CHECK ("Sha256" ~ '^[a-f0-9]{64}$'),
    "State" integer NOT NULL CHECK ("State" BETWEEN 1 AND 3),
    "CreatedAt" timestamp with time zone NOT NULL,
    "PublishedAt" timestamp with time zone,
    CHECK (("State" = 3) = ("PublishedAt" IS NOT NULL))
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_InternalDocumentRevisions_DocumentId_Number"
    ON public."InternalDocumentRevisions" ("DocumentId", "Number");

CREATE TABLE IF NOT EXISTS public."InternalDocumentEvents" (
    "Id" uuid PRIMARY KEY,
    "DocumentId" uuid NOT NULL,
    "RevisionId" uuid NOT NULL REFERENCES public."InternalDocumentRevisions"("Id") ON DELETE RESTRICT,
    "Kind" integer NOT NULL CONSTRAINT "CK_InternalDocumentEvents_Kind_1_8" CHECK ("Kind" BETWEEN 1 AND 8),
    "ActorUserId" varchar(256) NOT NULL,
    "ActorName" varchar(256) NOT NULL,
    "Note" varchar(1000) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_InternalDocumentEvents_DocumentId_CreatedAt"
    ON public."InternalDocumentEvents" ("DocumentId", "CreatedAt");

-- El esquema original solo admitía hasta Downloaded (7). Restored (8) también se audita.
-- Sustituir el CHECK original una sola vez, dentro de la transacción de arranque del SGSI.
DO $restore$
BEGIN
    IF EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'public."InternalDocumentEvents"'::regclass
          AND contype = 'c' AND conname = 'InternalDocumentEvents_Kind_check'
    ) THEN
        ALTER TABLE public."InternalDocumentEvents"
            DROP CONSTRAINT "InternalDocumentEvents_Kind_check",
            ADD CONSTRAINT "CK_InternalDocumentEvents_Kind_1_8" CHECK ("Kind" BETWEEN 1 AND 8);
    END IF;
END;
$restore$;
