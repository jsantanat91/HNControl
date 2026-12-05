-- Apply after 20261204_solution_proposals.sql.
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_attribute
        WHERE attrelid = '"SolutionProposals"'::regclass AND attname = 'SurveyId' AND attnotnull)
    THEN
        ALTER TABLE "SolutionProposals" ALTER COLUMN "SurveyId" DROP NOT NULL;
    END IF;

    IF EXISTS (SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('"IX_SolutionProposals_SurveyId"')
            AND COALESCE(pg_get_expr(indpred, indrelid), '') NOT LIKE '%"SurveyId" IS NOT NULL%')
    THEN
        DROP INDEX "IX_SolutionProposals_SurveyId";
    END IF;

    CREATE UNIQUE INDEX IF NOT EXISTS "IX_SolutionProposals_SurveyId" ON "SolutionProposals" ("SurveyId")
        WHERE "SurveyId" IS NOT NULL AND "VoidedAt" IS NULL;
END;
$$;
