namespace HierarchyComposer.Tests;

using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Functions;
using Microsoft.Data.Sqlite;
using Model;
using NUnit.Framework;

public class DatabaseComposerTests
{
    private static readonly string TestFilePath = Path.Combine(".", "temp_hierarchy_integration_test.db")!;

    [SetUp]
    public void Setup()
    {
        CleanDatabaseFile();
    }

    [TearDown]
    public void TearDown()
    {
        CleanDatabaseFile();
    }

    private static void CleanDatabaseFile()
    {
        if (File.Exists(TestFilePath))
            File.Delete(TestFilePath);
    }

    [Test]
    public void ComposeDatabase_WhenNodesShareBoundsAndMetadata_ReusesFirstValuesAndPreservesLinks()
    {
        var nodes = new HierarchyNode[]
        {
            new()
            {
                NodeId = 3,
                AABB = new AabbItem(Vector3.Zero, Vector3.One),
                PDMSData = { { "Tag", "Pump" }, { "Area", "Deck" } },
            },
            new()
            {
                NodeId = 1,
                AABB = new AabbItem(Vector3.Zero, new Vector3(1.001f)),
                PDMSData = { { "Tag", "PUMP" } },
            },
            new() { NodeId = 2 },
        };

        new DatabaseComposer().ComposeDatabase(nodes, TestFilePath);

        using var connection = new SqliteConnection($"Data Source={TestFilePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT n.Id, n.AABBId, a.max_x, p.Key, p.Value
            FROM Nodes n
            LEFT JOIN AABBs a ON a.Id = n.AABBId
            JOIN NodeToPdmsEntry m ON m.NodeId = n.Id
            JOIN PDMSEntries p ON p.Id = m.PDMSEntryId
            ORDER BY n.Id, p.Key
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<(long, long?, double?, string, string)>();
        while (reader.Read())
        {
            rows.Add(
                (
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetDouble(2),
                    reader.GetString(3),
                    reader.GetString(4)
                )
            );
        }

        Assert.That(
            rows,
            Is.EqualTo(
                new (long, long?, double?, string, string)[]
                {
                    (1, 1, 1, "Tag", "Pump"),
                    (2, null, null, "Info:", "No E3D data available for selected part."),
                    (3, 1, 1, "Area", "Deck"),
                    (3, 1, 1, "Tag", "Pump"),
                }
            )
        );
    }

    [Test]
    public void ComposeDatabase_DoesSerializeFullNodeToDatabase_WithoutCrashing()
    {
        // This test does not at the time of writing actually check that the output is correct.
        // But it will at least check if something is really wrong.
        var databaseComposer = new DatabaseComposer();

        var nodes = new List<HierarchyNode>()
        {
            new HierarchyNode()
            {
                NodeId = 1,
                Name = "23L0001",
                HasMesh = true,
                ParentId = null,
                OptionalDiagnosticInfo = @"{ ""someProp"" : ""someVal"" }",
                RefNoDb = 2,
                RefNoSequence = 3,
                TopNodeId = 1,
                PDMSData = new Dictionary<string, string>() { { "Tag", "23L0001" } },
                AABB = new AabbItem(-Vector3.One, Vector3.One),
            },
        };

        databaseComposer.ComposeDatabase(nodes, TestFilePath);

        Assert.That(TestFilePath, Does.Exist.IgnoreDirectories);

        var databaseFileInfo = new FileInfo(TestFilePath);
        Assert.That(databaseFileInfo, Has.Length.GreaterThan(0)); // Simple check that anything happened to the database.
    }
}
