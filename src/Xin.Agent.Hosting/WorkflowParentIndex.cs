using FluentMigrator;

namespace Xin.Agent.Hosting;

// Elsa Dapper 3.11 filters on this column, but persists its value only in WorkflowState.
[Migration(100001, "Xin: indexed Elsa parent workflow lookup")]
public sealed class WorkflowParentIndex : Migration
{
    public override void Up()
    {
        Execute.Sql("""
            ALTER TABLE WorkflowInstances ADD COLUMN ParentWorkflowInstanceId TEXT
                GENERATED ALWAYS AS (json_extract(WorkflowState, '$.parentWorkflowInstanceId')) VIRTUAL;
            CREATE INDEX IX_Xin_WorkflowInstances_Parent ON WorkflowInstances(ParentWorkflowInstanceId);
            """);
    }

    public override void Down()
    {
        Execute.Sql("""
            DROP INDEX IX_Xin_WorkflowInstances_Parent;
            ALTER TABLE WorkflowInstances DROP COLUMN ParentWorkflowInstanceId;
            """);
    }
}
