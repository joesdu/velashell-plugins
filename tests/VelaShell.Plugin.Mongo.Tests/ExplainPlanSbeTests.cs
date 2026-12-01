using MongoDB.Bson;
using VelaShell.Plugin.Mongo.Analysis;

namespace VelaShell.Plugin.Mongo.Tests;

/// <summary>
/// SBE(<c>explainVersion: "2"</c>)形态的执行计划:executionStages 是槽位执行树(project / group / ixseek),
/// 阶段树要按 <c>winningPlan.queryPlan</c> 建。样本取自 MongoDB 9.0.8 的真实输出(删掉了无关字段)。
/// </summary>
[TestClass]
public sealed class ExplainPlanSbeTests
{
    /// <summary>
    /// <c>db.orders.explain("allPlansExecution").aggregate([{ $match: { status: "paid" } }, { $group: { _id: "$status", n: { $sum: 1 } } }])</c>,
    /// 两个候选索引 status_1_createdAt_-1 / status_1_total_1,$group 下推进 SBE。
    /// </summary>
    private static BsonDocument SbeGroup() => BsonDocument.Parse("""
        {
          "explainVersion": "2",
          "queryPlanner": {
            "namespace": "shop.orders",
            "parsedQuery": { "status": { "$eq": "paid" } },
            "optimizedPipeline": true,
            "winningPlan": {
              "isCached": false,
              "queryPlan": {
                "stage": "GROUP", "planNodeId": 3,
                "inputStage": {
                  "stage": "PROJECTION_COVERED", "planNodeId": 2, "transformBy": { "status": true, "_id": false },
                  "inputStage": {
                    "stage": "IXSCAN", "planNodeId": 1, "keyPattern": { "status": 1, "createdAt": -1 }, "indexName": "status_1_createdAt_-1",
                    "direction": "forward", "indexBounds": { "status": [ "[\"paid\", \"paid\"]" ], "createdAt": [ "[MaxKey, MinKey]" ] } } } },
              "slotBasedPlan": { "slots": "$$RESULT=s6 env: { }", "stages": "[3] project ... [1] ixseek ..." }
            },
            "rejectedPlans": [
              { "isCached": false, "stage": "PROJECTION_COVERED", "transformBy": { "status": 1, "_id": 0 },
                "inputStage": { "stage": "IXSCAN", "keyPattern": { "status": 1, "total": 1 }, "indexName": "status_1_total_1", "direction": "forward",
                  "indexBounds": { "status": [ "[\"paid\", \"paid\"]" ], "total": [ "[MinKey, MaxKey]" ] } } }
            ]
          },
          "executionStats": {
            "executionSuccess": true, "nReturned": 1, "executionTimeMillis": 2, "totalKeysExamined": 100, "totalDocsExamined": 0,
            "executionStages": {
              "stage": "project", "planNodeId": 3, "nReturned": 1, "executionTimeMillisEstimate": 0, "opens": 1, "closes": 1, "isEOF": 1,
              "inputStage": {
                "stage": "group", "planNodeId": 3, "nReturned": 1, "executionTimeMillisEstimate": 0, "isEOF": 1, "groupBySlots": [ { "$numberLong": "5" } ],
                "inputStage": {
                  "stage": "project", "planNodeId": 3, "nReturned": 100, "executionTimeMillisEstimate": 0, "isEOF": 1,
                  "inputStage": {
                    "stage": "ixseek", "planNodeId": 1, "nReturned": 100, "executionTimeMillisEstimate": 0, "isEOF": 1,
                    "indexName": "status_1_createdAt_-1", "keysExamined": 100, "seeks": 1, "numReads": 101 } } } },
            "allPlansExecution": [
              { "nReturned": 100, "executionTimeMillisEstimate": 0, "totalKeysExamined": 100, "totalDocsExamined": 0, "score": 2.9903990099009903,
                "executionStages": { "isCached": false, "stage": "PROJECTION_COVERED", "nReturned": 100, "works": 101, "transformBy": { "status": 1, "_id": 0 },
                  "inputStage": { "stage": "IXSCAN", "nReturned": 100, "works": 101, "keyPattern": { "status": 1, "createdAt": -1 }, "indexName": "status_1_createdAt_-1", "keysExamined": 100 } } },
              { "nReturned": 100, "executionTimeMillisEstimate": 0, "totalKeysExamined": 100, "totalDocsExamined": 0, "score": 2.9903990099009903,
                "executionStages": { "isCached": false, "stage": "PROJECTION_COVERED", "nReturned": 100, "works": 101, "transformBy": { "status": 1, "_id": 0 },
                  "inputStage": { "stage": "IXSCAN", "nReturned": 100, "works": 101, "keyPattern": { "status": 1, "total": 1 }, "indexName": "status_1_total_1", "keysExamined": 100 } } }
            ]
          },
          "command": { "aggregate": "orders", "pipeline": [ { "$match": { "status": "paid" } }, { "$group": { "_id": "$status", "n": { "$sum": 1 } } } ], "cursor": {}, "$db": "shop" },
          "ok": 1
        }
        """);

    [TestMethod]
    public void Sbe_TreeComesFromTheQueryPlanNotTheSlotTree()
    {
        var plan = ExplainPlan.Parse(SbeGroup());
        Assert.AreEqual("IXSCAN,PROJECTION_COVERED,GROUP", string.Join(",", plan.Stages.Select(static s => s.Name)));
        Assert.AreEqual("IXSCAN status_1_createdAt_-1", plan.Summary);
        Assert.IsTrue(plan.IsAggregate);
        Assert.IsTrue(plan.HasExecutionStats);
        Assert.IsFalse(plan.Tree.Any(static s => s.Name is "project" or "group" or "ixseek"), "槽位阶段不进树");
    }

    [TestMethod]
    public void Sbe_TotalsFromTopLevelAndStageStatsByPlanNodeId()
    {
        var plan = ExplainPlan.Parse(SbeGroup());
        Assert.AreEqual(1L, plan.NReturned);
        Assert.AreEqual(100L, plan.TotalKeysExamined);
        Assert.AreEqual(0L, plan.TotalDocsExamined);
        Assert.AreEqual(2L, plan.TotalMs);
        ExplainStage scan = plan.Stages[0];
        Assert.AreEqual(100L, scan.NReturned, "planNodeId 1 → ixseek");
        Assert.AreEqual(100L, scan.KeysExamined);
        Assert.IsNull(scan.DocsExamined, "槽位树里没有对应量,留空");
        Assert.IsNull(scan.Works);
        Assert.AreEqual(1L, plan.Stages[2].NReturned, "GROUP 取 planNodeId 3 最外层的 project");
        Assert.IsNull(plan.Stages[1].NReturned, "planNodeId 2 在槽位树里没有阶段");
    }

    [TestMethod]
    public void Sbe_CandidatesMatchTrialRunsBeforeTheGroupPushdown()
    {
        var plan = ExplainPlan.Parse(SbeGroup());
        Assert.HasCount(2, plan.Candidates);
        Assert.IsTrue(plan.Candidates[0].Winner);
        Assert.AreEqual("IXSCAN status_1_createdAt_-1 → PROJECTION_COVERED → GROUP", plan.Candidates[0].Chain);
        Assert.AreEqual(101L, plan.Candidates[0].Works);
        Assert.IsFalse(plan.Candidates[1].Winner);
        Assert.AreEqual(101L, plan.Candidates[1].Works);
    }

    [TestMethod]
    public void Sbe_WithoutExecutionStatsStillBuildsTheTree()
    {
        BsonDocument explain = SbeGroup();
        explain.Remove("executionStats");
        var plan = ExplainPlan.Parse(explain);
        Assert.AreEqual("IXSCAN,PROJECTION_COVERED,GROUP", string.Join(",", plan.Stages.Select(static s => s.Name)));
        Assert.IsNull(plan.Stages[0].NReturned);
        Assert.IsFalse(plan.HasExecutionStats);
    }
}
