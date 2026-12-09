using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Host.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialHarness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "agent_runs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Repository = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    IssueNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    TriggeredBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    BranchName = table.Column<string>(type: "TEXT", maxLength: 180, nullable: true),
                    PullRequestNumber = table.Column<int>(type: "INTEGER", nullable: true),
                    ModelUsed = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    TokenBudget = table.Column<int>(type: "INTEGER", nullable: false),
                    MaxIterations = table.Column<int>(type: "INTEGER", nullable: false),
                    PromptTokens = table.Column<int>(type: "INTEGER", nullable: false),
                    CompletionTokens = table.Column<int>(type: "INTEGER", nullable: false),
                    IterationsUsed = table.Column<int>(type: "INTEGER", nullable: false),
                    DiagnosticSummary = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: true),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    CompletedAtUtc = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_runs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "control_plane_state",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    KillSwitchEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    KillSwitchReason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    UpdatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_control_plane_state", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "eval_run_reports",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Repository = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    TargetEnvironmentUrl = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    ModelName = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    TotalScenarios = table.Column<int>(type: "INTEGER", nullable: false),
                    PassedScenarios = table.Column<int>(type: "INTEGER", nullable: false),
                    TaskCompletionRate = table.Column<double>(type: "REAL", nullable: false),
                    ResourceFirstRate = table.Column<double>(type: "REAL", nullable: false),
                    SelfCorrectionRate = table.Column<double>(type: "REAL", nullable: false),
                    TotalToolCalls = table.Column<int>(type: "INTEGER", nullable: false),
                    ConfusedToolCalls = table.Column<int>(type: "INTEGER", nullable: false),
                    TotalTokens = table.Column<int>(type: "INTEGER", nullable: false),
                    SummaryMarkdown = table.Column<string>(type: "TEXT", maxLength: 8000, nullable: false),
                    CreatedAtUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_eval_run_reports", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "incidents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Repository = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    Signature = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ServiceName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    RequestName = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    ExceptionType = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 240, nullable: false),
                    Summary = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    SampleTraceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    OccurrenceCount = table.Column<int>(type: "INTEGER", nullable: false),
                    GitHubIssueNumber = table.Column<int>(type: "INTEGER", nullable: true),
                    FirstSeenAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    LastSeenAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    CooldownUntilUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_incidents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "eval_scenario_results",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    EvalRunReportId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ScenarioName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Passed = table.Column<bool>(type: "INTEGER", nullable: false),
                    ReadResourceBeforeWrite = table.Column<bool>(type: "INTEGER", nullable: false),
                    ToolCalls = table.Column<int>(type: "INTEGER", nullable: false),
                    ErrorResponsesReceived = table.Column<int>(type: "INTEGER", nullable: false),
                    RecoveredInOneTurn = table.Column<int>(type: "INTEGER", nullable: false),
                    ConfusedCalls = table.Column<int>(type: "INTEGER", nullable: false),
                    FailureReason = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_eval_scenario_results", x => x.Id);
                    table.ForeignKey(
                        name: "FK_eval_scenario_results_eval_run_reports_EvalRunReportId",
                        column: x => x.EvalRunReportId,
                        principalTable: "eval_run_reports",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_agent_runs_CreatedAtUtc",
                table: "agent_runs",
                column: "CreatedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_agent_runs_Repository_IssueNumber",
                table: "agent_runs",
                columns: new[] { "Repository", "IssueNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_eval_scenario_results_EvalRunReportId",
                table: "eval_scenario_results",
                column: "EvalRunReportId");

            migrationBuilder.CreateIndex(
                name: "IX_incidents_Signature",
                table: "incidents",
                column: "Signature");

            migrationBuilder.CreateIndex(
                name: "IX_incidents_Status",
                table: "incidents",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agent_runs");

            migrationBuilder.DropTable(
                name: "control_plane_state");

            migrationBuilder.DropTable(
                name: "eval_scenario_results");

            migrationBuilder.DropTable(
                name: "incidents");

            migrationBuilder.DropTable(
                name: "eval_run_reports");
        }
    }
}
