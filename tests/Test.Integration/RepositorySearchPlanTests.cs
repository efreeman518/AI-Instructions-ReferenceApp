using EF.Common.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using System.Data.Common;
using System.Text.Json;
using System.Xml.Linq;
using TaskFlow.Application.Models;
using TaskFlow.Domain.Shared.Enums;
using TaskFlow.Infrastructure.Data;
using TaskFlow.Infrastructure.Repositories;
using Test.Integration.Infrastructure;
using Test.Support;

namespace Test.Integration;

/// <summary>Checks the actual EF statements in the SQL Server and PostgreSQL integration lanes.</summary>
[TestClass]
[TestCategory("Integration")]
public sealed class RepositorySearchPlanTests
{
    [ClassInitialize]
    public static async Task EnsureSchemaAsync(TestContext context)
    {
        if (IntegrationTestSetup.IsUnavailable(DbContainerFixture.StartupError))
            return;

        await using var db = DbContainerFixture.CreateTrxnContext();
        await db.Database.MigrateAsync(context.CancellationToken);
    }

    [TestInitialize]
    public void RequireDatabase() => IntegrationTestSetup.AssertAvailable("SQL", DbContainerFixture.StartupError);

    [TestMethod]
    [DataRow("Comment", "IX_Comment_TenantId_TaskItemId_Id", "TenantId,TaskItemId")]
    [DataRow("ChecklistItem", "IX_ChecklistItem_TenantId_TaskItemId_SortOrder_Id", "TenantId,TaskItemId")]
    [DataRow("Attachment", "IX_Attachment_TenantId_OwnerType_OwnerId_Id", "TenantId,OwnerType,OwnerId")]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task OwnerSearch_PageAndTotalSeekOnTenantAndOwner(string table, string index, string keyColumns)
    {
        var ct = TestContext.CancellationToken;
        using var captured = new SearchCommandCapture();
        await using var db = DbContainerFixture.CreateQueryContext(connString: null, captured);
        db.AllTenants = false;
        db.TenantId = TestConstants.TenantId;
        await db.Database.OpenConnectionAsync(ct);

        var ownerId = Guid.CreateVersion7();
        switch (table)
        {
            case "Comment":
                await new CommentRepositoryQuery(db).SearchCommentsAsync(new SearchRequest<CommentSearchFilter>
                {
                    PageSize = 5, PageIndex = 1, Filter = new() { TaskItemId = ownerId, SearchTerm = "evidence" }
                }, includeTotal: true, ct);
                break;
            case "ChecklistItem":
                await new ChecklistItemRepositoryQuery(db).SearchChecklistItemsAsync(new SearchRequest<ChecklistItemSearchFilter>
                {
                    PageSize = 5, PageIndex = 1, Filter = new() { TaskItemId = ownerId, SearchTerm = "evidence", IsCompleted = false }
                }, includeTotal: true, ct);
                break;
            case "Attachment":
                await new AttachmentRepositoryQuery(db).SearchAttachmentsAsync(new SearchRequest<AttachmentSearchFilter>
                {
                    PageSize = 5, PageIndex = 1,
                    Filter = new() { OwnerType = AttachmentOwnerType.TaskItem, OwnerId = ownerId, SearchTerm = "evidence", ContentTypes = ["text/plain"] }
                }, includeTotal: true, ct);
                break;
            default:
                Assert.Fail($"Unknown table {table}.");
                break;
        }

        Assert.HasCount(2, captured.Commands, "Check both the page and the total.");
        foreach (var command in captured.Commands)
            await AssertIndexBoundsReadAsync(command, table, index, keyColumns.Split(','), ordered: !IsCount(command), ct);
    }

    [TestMethod]
    [DataRow("Category", "IX_Category_TenantId_SortOrder_Name_Id")]
    [DataRow("Tag", "IX_Tag_TenantId_Name")]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task MetadataSearch_DefaultPageSeeksOnTenant(string table, string index)
    {
        var ct = TestContext.CancellationToken;
        using var captured = new SearchCommandCapture();
        await using var db = DbContainerFixture.CreateQueryContext(connString: null, captured);
        db.AllTenants = false;
        db.TenantId = TestConstants.TenantId;
        await db.Database.OpenConnectionAsync(ct);

        if (table == "Category")
        {
            await new CategoryRepositoryQuery(db).SearchCategoriesAsync(new SearchRequest<CategorySearchFilter>
            {
                PageSize = 5, PageIndex = 1, Filter = new() { SearchTerm = "metadata" }
            }, ct: ct);
        }
        else
        {
            await new TagRepositoryQuery(db).SearchTagsAsync(new SearchRequest<TagSearchFilter>
            {
                PageSize = 5, PageIndex = 1, Filter = new() { SearchTerm = "metadata" }
            }, ct: ct);
        }

        Assert.HasCount(1, captured.Commands);
        await AssertIndexBoundsReadAsync(captured.Commands.Single(), table, index, ["TenantId"], ordered: true, ct);
    }

    [TestMethod]
    [DataRow("Category", "IX_Category_TenantId_Name")]
    [DataRow("Tag", "IX_Tag_TenantId_Name")]
    [Timeout(120000, CooperativeCancellation = true)]
    public async Task MetadataCapacity_CountSeeksOnTenantAndStopsAtTheCap(string table, string index)
    {
        var ct = TestContext.CancellationToken;
        using var captured = new SearchCommandCapture();
        await using var db = DbContainerFixture.CreateTrxnContext(connString: null, captured);
        var tenantId = Guid.CreateVersion7();
        db.AllTenants = false;
        db.TenantId = tenantId;
        await db.Database.OpenConnectionAsync(ct);

        var repository = new TaskMetadataCapacityRepository(db);
        if (table == "Category")
            await repository.EnsureCategoryCapacityAsync(tenantId, ct);
        else
            await repository.EnsureTagCapacityAsync(tenantId, ct);

        Assert.HasCount(1, captured.Commands);
        var command = captured.Commands.Single();
        Assert.IsTrue(IsCount(command), "Expected a count on a limited tenant read.");
        await AssertIndexBoundsReadAsync(command, table, index, ["TenantId"], ordered: false, ct, limitedCount: true);
    }

    private static bool IsCount(DbCommand command) =>
        command.CommandText.StartsWith("SELECT count(", StringComparison.OrdinalIgnoreCase);

    private static async Task AssertIndexBoundsReadAsync(
        DbCommand command, string table, string index, string[] keys, bool ordered,
        CancellationToken ct, bool limitedCount = false)
    {
        if (ordered)
            StringAssert.Contains(command.CommandText, "ORDER BY", "The page requires an explicit order.");

        // Retain the captured operation, SQL, and parameter types. Planner settings only stabilize
        // the choice of access path on the small shared test database.
        if (command is NpgsqlCommand)
        {
            var connection = command.Connection!;
            await SetAsync(connection, "SET enable_seqscan = off; SET enable_bitmapscan = off; SET enable_sort = off; SET enable_incremental_sort = off", ct);
            try
            {
                command.CommandText = "EXPLAIN (FORMAT JSON) " + command.CommandText;
                var result = (string)(await command.ExecuteScalarAsync(ct))!;
                using var plan = JsonDocument.Parse(result);
                var nodes = PostgresNodes(plan.RootElement[0].GetProperty("Plan")).ToArray();
                var read = nodes.Single(node => node.TryGetProperty("Relation Name", out var name) && name.GetString() == table);
                Assert.IsTrue(read.TryGetProperty("Index Name", out var indexName), result);
                Assert.AreEqual(index, indexName.GetString(), result);
                Assert.IsTrue(read.TryGetProperty("Index Cond", out var indexCondition), result);
                var condition = indexCondition.GetString()!;
                foreach (var key in keys)
                    StringAssert.Contains(condition, key + "\" = ", result);
                if (ordered)
                    Assert.IsFalse(nodes.Any(node => node.GetProperty("Node Type").GetString()!.Contains("Sort", StringComparison.Ordinal)), result);
                if (limitedCount)
                    Assert.IsTrue(nodes.Any(node => node.GetProperty("Node Type").GetString() == "Limit"), result);
            }
            finally
            {
                await SetAsync(connection, "RESET enable_seqscan; RESET enable_bitmapscan; RESET enable_sort; RESET enable_incremental_sort", CancellationToken.None);
            }

            return;
        }

        // The hint names the index, without supplying the seek keys. The real predicates must
        // produce those keys in the Showplan, which a forced broad scan or residual filter cannot do.
        var source = $"FROM [{TaskFlowDbContextBase.SchemaName}].[{table}] AS [";
        var start = command.CommandText.IndexOf(source, StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start, command.CommandText);
        var aliasEnd = command.CommandText.IndexOf(']', start + source.Length) + 1;
        command.CommandText = command.CommandText.Insert(aliasEnd, $" WITH (FORCESEEK ({index} ({keys[0]})))");
        var sqlConnection = command.Connection!;
        await SetAsync(sqlConnection, "SET SHOWPLAN_XML ON", ct);
        try
        {
            var result = (string)(await command.ExecuteScalarAsync(ct))!;
            var plan = XDocument.Parse(result);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var read = plan.Descendants(ns + "IndexScan").Single(element =>
                (string?)element.Element(ns + "Object")?.Attribute("Index") == $"[{index}]");
            var seekKeys = read.Descendants(ns + "SeekPredicates").Descendants(ns + "RangeColumns")
                .Elements(ns + "ColumnReference").Select(column => (string?)column.Attribute("Column")).ToArray();
            foreach (var key in keys)
                Assert.Contains(key, seekKeys, result);
            if (ordered)
                Assert.IsFalse(plan.Descendants(ns + "RelOp").Any(node => (string?)node.Attribute("PhysicalOp") == "Sort"), result);
            if (limitedCount)
                Assert.IsTrue(plan.Descendants(ns + "Top").Any(), result);
        }
        finally
        {
            await SetAsync(sqlConnection, "SET SHOWPLAN_XML OFF", CancellationToken.None);
        }
    }

    private static IEnumerable<JsonElement> PostgresNodes(JsonElement node)
    {
        yield return node;
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            foreach (var descendant in PostgresNodes(child))
                yield return descendant;
        }
    }

    private static async Task SetAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed class SearchCommandCapture : DbCommandInterceptor, IDisposable
    {
        public List<DbCommand> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command switch
            {
                NpgsqlCommand postgres => postgres.Clone(),
                SqlCommand sqlServer => sqlServer.Clone(),
                _ => throw new InvalidOperationException("Expected a SQL Server or PostgreSQL command.")
            });
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public void Dispose()
        {
            foreach (var command in Commands)
                command.Dispose();
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
