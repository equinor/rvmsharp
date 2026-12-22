namespace HierarchyComposer.Model;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.Data.Sqlite;

public struct NodePdmsEntryMapItem
{
    public required uint NodeId;
    public required int PdmsEntryId;
}

public static class NodePdmsEntryTable
{
    private const string NodeToPdmsEntryTable = "NodeToPdmsEntry";

    public static void CreateTable(SqliteCommand command)
    {
        command.CommandText = $"""
                        CREATE TABLE {NodeToPdmsEntryTable} (
                            NodeId INTEGER NOT NULL,
                            PDMSEntryId INTEGER NOT NULL,
                            PRIMARY KEY (NodeId, PDMSEntryId)) WITHOUT ROWID
                            ;
            """;
        command.ExecuteNonQuery();
    }

    public static void RawInsertBatch(SqliteConnection connection, IEnumerable<NodePdmsEntryMapItem> nodePdmsEntries)
    {
        const int chunkSize = 1_000_000;

        // Sort within each batch so ordering for the primary key never buffers the entire model.
        foreach (var chunk in nodePdmsEntries.Chunk(chunkSize))
        {
            Array.Sort(chunk, static (a, b) =>
            {
                var byNode = a.NodeId.CompareTo(b.NodeId);
                return byNode != 0 ? byNode : a.PdmsEntryId.CompareTo(b.PdmsEntryId);
            });
            var stopwatch = Stopwatch.StartNew();
            InsertChunk(connection, chunk);
            stopwatch.Stop();
            Console.WriteLine($"Inserted chunk in {stopwatch.ElapsedMilliseconds} ms");
        }
    }

    private static void InsertChunk(SqliteConnection connection, IEnumerable<NodePdmsEntryMapItem> chunk)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();

        command.CommandText =
            $"INSERT INTO {NodeToPdmsEntryTable} (NodeId, PDMSEntryId) VALUES ($NodeId, $PDMSEntryId);";

        var nodeIdParameter = command.CreateParameter();
        nodeIdParameter.ParameterName = "$NodeId";
        var pdmsEntryIdParameter = command.CreateParameter();
        pdmsEntryIdParameter.ParameterName = "$PDMSEntryId";

        command.Parameters.AddRange(new[] { nodeIdParameter, pdmsEntryIdParameter });

        foreach (var pdmsEntry in chunk)
        {
            nodeIdParameter.Value = pdmsEntry.NodeId;
            pdmsEntryIdParameter.Value = pdmsEntry.PdmsEntryId;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public static void CreateIndexes(SqliteCommand cmd)
    {
        // Indexes are most efficient when the most selective columns come first.
        // The primary key (NodeId, PDMSEntryId) already covers queries for all PDMSEntryIds of a given NodeId.
        // To efficiently query all NodeIds for a given PDMSEntryId, a reverse index on (PDMSEntryId, NodeId) is created.
        cmd.CommandText =
            $"CREATE INDEX IX_{NodeToPdmsEntryTable}_PdmsEntryIdToNodeId ON {NodeToPdmsEntryTable} (PDMSEntryId, NodeId)";
        cmd.ExecuteNonQuery();
    }
}
