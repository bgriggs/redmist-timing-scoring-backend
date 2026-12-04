using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using RedMist.Backend.Shared;
using RedMist.Backend.Shared.Models;
using RedMist.Backend.Shared.Utilities;
using RedMist.Database;
using RedMist.EventOrchestration.Models;
using RedMist.EventOrchestration.Services;
using RedMist.EventProcessor.Tests.Utilities;
using RedMist.TimingAndScoringService.Tests.EventOrchestration.Utilities;
using RedMist.TimingCommon.Models;
using RedMist.TimingCommon.Models.Configuration;
using StackExchange.Redis;
using System.Text.Json;

namespace RedMist.TimingAndScoringService.Tests.EventOrchestration.Services;

/// <summary>
/// Covers the reconciliation decisions the orchestrator makes: which per-event jobs must exist,
/// when a job is recreated, what is torn down for an expired event, and how Redis is scaled.
/// The Kubernetes API itself is a <see cref="FakeKubernetes"/> stand-in.
/// </summary>
[TestClass]
public class OrchestrationServiceTests
{
    private const string Namespace = "timing-prod";

    private Mock<ILoggerFactory> loggerFactory = null!;
    private Mock<IDatabase> cache = null!;
    private Mock<ISubscriber> subscriber = null!;
    private Mock<IConnectionMultiplexer> cacheMux = null!;
    private IDbContextFactory<TsContext> dbFactory = null!;
    private FakeKubernetes k8s = null!;

    [TestInitialize]
    public void Setup()
    {
        loggerFactory = new Mock<ILoggerFactory>();
        loggerFactory.Setup(x => x.CreateLogger(It.IsAny<string>())).Returns(new Mock<ILogger>().Object);

        cache = new Mock<IDatabase>();
        subscriber = new Mock<ISubscriber>();
        cacheMux = new Mock<IConnectionMultiplexer>();
        cacheMux.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(cache.Object);
        cacheMux.Setup(x => x.GetSubscriber(It.IsAny<object>())).Returns(subscriber.Object);

        var options = new DbContextOptionsBuilder<TsContext>()
            .UseInMemoryDatabase($"OrchestrationServiceTests_{Guid.NewGuid()}")
            .Options;
        dbFactory = new TestDbContextFactory(options);

        k8s = new FakeKubernetes();
    }

    private OrchestrationService CreateService(Dictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? [])
            .Build();
        var eventsChecker = new Mock<EventsChecker>(cacheMux.Object, dbFactory, new FakeHybridCache());
        return new OrchestrationService(loggerFactory.Object, cacheMux.Object, dbFactory, eventsChecker.Object,
            configuration, () => k8s.Object);
    }

    private static ContainerDetails Processor(bool isService = true) =>
        new("bigmission/redmist-event-processor", "1.2.3", "{0}-evt-{1}-event-processor", isService,
            "100m", "220Mi", "350m", "800Mi");

    private async Task SeedAsync(int orgId, string shortName, string controlLogType, int eventId,
        TimingSource timingSource = TimingSource.Relay)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        db.Organizations.Add(new Organization
        {
            Id = orgId,
            ClientId = $"client-{orgId}",
            Name = $"Org {orgId}",
            ShortName = shortName,
            ControlLogType = controlLogType
        });
        db.Events.Add(new RedMist.TimingCommon.Models.Configuration.Event
        {
            Id = eventId,
            OrganizationId = orgId,
            Name = "Test Event",
            TimingSource = timingSource
        });
        await db.SaveChangesAsync();
    }

    #region Redis replica scaling

    [TestMethod]
    public async Task EnsureRedisReplicasAsync_NoLiveEvents_ScalesDownToOneReplica()
    {
        var svc = CreateService(new Dictionary<string, string?> { ["Redis:FailoverName"] = "rmredis" });

        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 0, CancellationToken.None);

        Assert.HasCount(1, k8s.CustomObjectPatches);
        var patch = k8s.CustomObjectPatches[0];
        Assert.AreEqual("databases.spotahome.com", patch.Group);
        Assert.AreEqual("redisfailovers", patch.Plural);
        Assert.AreEqual("rmredis", patch.Name);
        Assert.AreEqual(Namespace, patch.Namespace);
        StringAssert.Contains(PatchContent(patch), "\"replicas\":1");
    }

    [TestMethod]
    public async Task EnsureRedisReplicasAsync_LiveEventsPresent_ScalesUpToTwoReplicas()
    {
        var svc = CreateService();

        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 3, CancellationToken.None);

        Assert.HasCount(1, k8s.CustomObjectPatches);
        StringAssert.Contains(PatchContent(k8s.CustomObjectPatches[0]), "\"replicas\":2");
        // Default failover name when nothing is configured.
        Assert.AreEqual("redis", k8s.CustomObjectPatches[0].Name);
    }

    [TestMethod]
    public async Task EnsureRedisReplicasAsync_DemandUnchanged_DoesNotPatchAgain()
    {
        var svc = CreateService();

        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 1, CancellationToken.None);
        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 5, CancellationToken.None);

        Assert.HasCount(1, k8s.CustomObjectPatches, "Both counts want 2 replicas, so only the first should patch");
    }

    [TestMethod]
    public async Task EnsureRedisReplicasAsync_DemandChanges_PatchesAgain()
    {
        var svc = CreateService();

        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 1, CancellationToken.None);
        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 0, CancellationToken.None);

        Assert.HasCount(2, k8s.CustomObjectPatches);
        StringAssert.Contains(PatchContent(k8s.CustomObjectPatches[0]), "\"replicas\":2");
        StringAssert.Contains(PatchContent(k8s.CustomObjectPatches[1]), "\"replicas\":1");
    }

    [TestMethod]
    public async Task EnsureRedisReplicasAsync_FailoverNotFound_SwallowsAndRetriesOnNextPass()
    {
        var svc = CreateService();
        k8s.PatchCustomObjectError = FakeKubernetes.NotFound();

        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 1, CancellationToken.None);

        // A failed patch must not be remembered as the current state, otherwise the cluster would
        // stay at the wrong replica count forever.
        k8s.PatchCustomObjectError = null;
        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 1, CancellationToken.None);

        Assert.HasCount(1, k8s.CustomObjectPatches);
        StringAssert.Contains(PatchContent(k8s.CustomObjectPatches[0]), "\"replicas\":2");
    }

    [TestMethod]
    public async Task EnsureRedisReplicasAsync_PatchThrows_SwallowsAndRetriesOnNextPass()
    {
        var svc = CreateService();
        k8s.PatchCustomObjectError = new InvalidOperationException("cluster unreachable");

        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 0, CancellationToken.None);

        k8s.PatchCustomObjectError = null;
        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 0, CancellationToken.None);

        Assert.HasCount(1, k8s.CustomObjectPatches, "The failed pass must not be recorded as the current state");
        StringAssert.Contains(PatchContent(k8s.CustomObjectPatches[0]), "\"replicas\":1");
    }

    [TestMethod]
    public async Task EnsureRedisReplicasAsync_UsesAMergePatch()
    {
        var svc = CreateService();

        await svc.EnsureRedisReplicasAsync(k8s.Object, Namespace, liveEventCount: 1, CancellationToken.None);

        // A strategic merge patch is not valid against a CRD; the replica change must be a merge patch.
        Assert.AreEqual(V1Patch.PatchType.MergePatch, ((V1Patch)k8s.CustomObjectPatches[0].Body).Type);
    }

    private static string PatchContent(CustomObjectPatch patch)
    {
        var v1Patch = (V1Patch)patch.Body;
        return v1Patch.Content?.ToString() ?? string.Empty;
    }

    #endregion

    #region Job lifecycle

    [TestMethod]
    public async Task EnsureJobRunningAsync_JobMissing_CreatesJobWithEventLabelsAndResources()
    {
        var svc = CreateService();

        await svc.EnsureJobRunningAsync(k8s.Object, Namespace, k8s.Jobs, "tst-evt-42-event-processor", 42,
            "Big Race", 7, "Test Org", Processor(isService: false), CancellationToken.None);

        Assert.HasCount(1, k8s.CreatedJobs);
        var job = k8s.CreatedJobs[0];
        Assert.AreEqual("tst-evt-42-event-processor", job.Metadata.Name);
        Assert.AreEqual(Namespace, job.Metadata.NamespaceProperty);
        Assert.AreEqual("42", job.Metadata.Labels["event_id"]);
        Assert.AreEqual("7", job.Metadata.Labels["organization_id"]);
        Assert.AreEqual("tst-evt-42-event-processor", job.Metadata.Labels["app"]);

        var container = job.Spec.Template.Spec.Containers[0];
        Assert.AreEqual("bigmission/redmist-event-processor:1.2.3", container.Image);
        Assert.AreEqual("100m", container.Resources.Requests["cpu"].ToString());
        Assert.AreEqual("220Mi", container.Resources.Requests["memory"].ToString());
        Assert.AreEqual("350m", container.Resources.Limits["cpu"].ToString());
        Assert.AreEqual("800Mi", container.Resources.Limits["memory"].ToString());
        Assert.AreEqual("42", container.Env.First(e => e.Name == "event_id").Value);
        Assert.AreEqual("7", container.Env.First(e => e.Name == "org_id").Value);
        Assert.AreEqual("OnFailure", job.Spec.Template.Spec.RestartPolicy);
        Assert.IsEmpty(k8s.DeletedJobs);
    }

    [TestMethod]
    public async Task EnsureJobRunningAsync_JobAlreadyRunning_LeavesItAlone()
    {
        var svc = CreateService();
        // Name casing differs; the lookup is case-insensitive so this still counts as existing.
        k8s.Jobs = JobList(NewJob("TST-EVT-42-EVENT-PROCESSOR", succeeded: 0, failed: 0));

        await svc.EnsureJobRunningAsync(k8s.Object, Namespace, k8s.Jobs, "tst-evt-42-event-processor", 42,
            "Big Race", 7, "Test Org", Processor(isService: false), CancellationToken.None);

        Assert.IsEmpty(k8s.CreatedJobs);
        Assert.IsEmpty(k8s.DeletedJobs);
    }

    [TestMethod]
    public async Task EnsureJobRunningAsync_JobSucceeded_DeletesAndRecreates()
    {
        var svc = CreateService();
        k8s.Jobs = JobList(NewJob("tst-evt-42-event-processor", succeeded: 1, failed: 0));

        await svc.EnsureJobRunningAsync(k8s.Object, Namespace, k8s.Jobs, "tst-evt-42-event-processor", 42,
            "Big Race", 7, "Test Org", Processor(isService: false), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "tst-evt-42-event-processor" }, k8s.DeletedJobs);
        Assert.HasCount(1, k8s.CreatedJobs);
        Assert.IsEmpty(k8s.DeletedServices, "Non-service containers have no service to delete");
    }

    [TestMethod]
    public async Task EnsureJobRunningAsync_JobFailed_DeletesAndRecreates()
    {
        var svc = CreateService();
        k8s.Jobs = JobList(NewJob("tst-evt-42-event-processor", succeeded: 0, failed: 3));

        await svc.EnsureJobRunningAsync(k8s.Object, Namespace, k8s.Jobs, "tst-evt-42-event-processor", 42,
            "Big Race", 7, "Test Org", Processor(isService: false), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "tst-evt-42-event-processor" }, k8s.DeletedJobs);
        Assert.HasCount(1, k8s.CreatedJobs);
    }

    [TestMethod]
    public async Task EnsureJobRunningAsync_CompletedServiceJob_DeletesAndRecreatesTheServiceToo()
    {
        var svc = CreateService();
        k8s.Jobs = JobList(NewJob("tst-evt-42-event-processor", succeeded: 1, failed: 0));

        await svc.EnsureJobRunningAsync(k8s.Object, Namespace, k8s.Jobs, "tst-evt-42-event-processor", 42,
            "Big Race", 7, "Test Org", Processor(isService: true), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "tst-evt-42-event-processor-service" }, k8s.DeletedServices);
        Assert.HasCount(1, k8s.CreatedJobs);
        Assert.HasCount(1, k8s.CreatedServices);
    }

    [TestMethod]
    public async Task EnsureJobRunningAsync_CompletedServiceJobWithNoService_StillRecreatesTheJob()
    {
        var svc = CreateService();
        k8s.Jobs = JobList(NewJob("tst-evt-42-event-processor", succeeded: 1, failed: 0));
        k8s.DeleteServiceError = FakeKubernetes.NotFound();

        await svc.EnsureJobRunningAsync(k8s.Object, Namespace, k8s.Jobs, "tst-evt-42-event-processor", 42,
            "Big Race", 7, "Test Org", Processor(isService: true), CancellationToken.None);

        Assert.HasCount(1, k8s.CreatedJobs, "A missing service must not stop the job from being recreated");
    }

    [TestMethod]
    public async Task EnsureJobRunningAsync_DeleteOfCompletedJobFails_DoesNotRecreate()
    {
        var svc = CreateService();
        k8s.Jobs = JobList(NewJob("tst-evt-42-event-processor", succeeded: 1, failed: 0));
        k8s.DeleteJobError = new InvalidOperationException("conflict");

        await svc.EnsureJobRunningAsync(k8s.Object, Namespace, k8s.Jobs, "tst-evt-42-event-processor", 42,
            "Big Race", 7, "Test Org", Processor(isService: false), CancellationToken.None);

        Assert.IsEmpty(k8s.CreatedJobs, "Recreating over a job that could not be deleted would collide");
    }

    [TestMethod]
    public async Task CreateJobAsync_ServiceContainer_CreatesClusterIpServiceSelectingTheJobPods()
    {
        var svc = CreateService();

        await svc.CreateJobAsync(k8s.Object, "tst-evt-42-event-processor", Namespace, Processor(isService: true),
            42, "Big Race", 7, "Test Org", CancellationToken.None);

        Assert.HasCount(1, k8s.CreatedServices);
        var service = k8s.CreatedServices[0];
        Assert.AreEqual("tst-evt-42-event-processor-service", service.Metadata.Name);
        Assert.AreEqual("ClusterIP", service.Spec.Type);
        Assert.AreEqual("tst-evt-42-event-processor", service.Spec.Selector["app"]);
        Assert.AreEqual(80, service.Spec.Ports[0].Port);
        Assert.AreEqual("8080", service.Spec.Ports[0].TargetPort.ToString());
        Assert.AreEqual(8080, k8s.CreatedJobs[0].Spec.Template.Spec.Containers[0].Ports[0].ContainerPort);
    }

    [TestMethod]
    public async Task CreateJobAsync_NonServiceContainer_CreatesNoServiceAndExposesNoPorts()
    {
        var svc = CreateService();

        await svc.CreateJobAsync(k8s.Object, "tst-evt-42-logger", Namespace, Processor(isService: false),
            42, "Big Race", 7, "Test Org", CancellationToken.None);

        Assert.IsEmpty(k8s.CreatedServices);
        Assert.IsNull(k8s.CreatedJobs[0].Spec.Template.Spec.Containers[0].Ports);
    }

    [TestMethod]
    public async Task CreateJobAsync_ServiceCreationFails_JobIsStillCreated()
    {
        var svc = CreateService();
        k8s.CreateServiceError = new InvalidOperationException("service already exists");

        await svc.CreateJobAsync(k8s.Object, "tst-evt-42-event-processor", Namespace, Processor(isService: true),
            42, "Big Race", 7, "Test Org", CancellationToken.None);

        Assert.HasCount(1, k8s.CreatedJobs);
    }

    #endregion

    #region Per-event job set

    [TestMethod]
    public async Task EnsureEventJobsAsync_OrganizationMissing_CreatesNothing()
    {
        var svc = CreateService();
        await SeedAsync(orgId: 7, "tst", controlLogType: "", eventId: 42);

        await svc.EnsureEventJobsAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 999 },
            k8s.Object, Namespace, k8s.Jobs, CancellationToken.None);

        Assert.IsEmpty(k8s.CreatedJobs);
    }

    [TestMethod]
    public async Task EnsureEventJobsAsync_EventDefinitionMissing_CreatesNothing()
    {
        var svc = CreateService();
        await SeedAsync(orgId: 7, "tst", controlLogType: "", eventId: 42);

        await svc.EnsureEventJobsAsync(new RelayConnectionEventEntry { EventId = 999, OrganizationId = 7 },
            k8s.Object, Namespace, k8s.Jobs, CancellationToken.None);

        Assert.IsEmpty(k8s.CreatedJobs);
    }

    [TestMethod]
    public async Task EnsureEventJobsAsync_NoControlLogConfigured_CreatesLoggerAndProcessorOnly()
    {
        var svc = CreateService();
        await SeedAsync(orgId: 7, "TST", controlLogType: "", eventId: 42);

        await svc.EnsureEventJobsAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 7 },
            k8s.Object, Namespace, k8s.Jobs, CancellationToken.None);

        CollectionAssert.AreEquivalent(
            new[] { "tst-evt-42-logger", "tst-evt-42-event-processor" },
            k8s.CreatedJobs.Select(j => j.Metadata.Name).ToArray());
    }

    [TestMethod]
    public async Task EnsureEventJobsAsync_ControlLogConfigured_AlsoCreatesControlLogJob()
    {
        var svc = CreateService();
        await SeedAsync(orgId: 7, "TST", controlLogType: "GoogleSheets", eventId: 42);

        await svc.EnsureEventJobsAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 7 },
            k8s.Object, Namespace, k8s.Jobs, CancellationToken.None);

        CollectionAssert.AreEquivalent(
            new[] { "tst-evt-42-control-log", "tst-evt-42-logger", "tst-evt-42-event-processor" },
            k8s.CreatedJobs.Select(j => j.Metadata.Name).ToArray());
    }

    [TestMethod]
    public async Task EnsureEventJobsAsync_ExternalTimingSourceWithImageConfigured_CreatesExternalSourceJob()
    {
        var svc = CreateService(new Dictionary<string, string?>
        {
            ["ExternalSource:Image"] = "bigmission/redmist-external",
            ["ExternalSource:Version"] = "9.9.9",
            ["ExternalSource:CpuRequest"] = "70m",
            ["ExternalSource:MemoryLimit"] = "600Mi"
        });
        await SeedAsync(orgId: 7, "TST", controlLogType: "", eventId: 42, TimingSource.External);

        await svc.EnsureEventJobsAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 7 },
            k8s.Object, Namespace, k8s.Jobs, CancellationToken.None);

        var external = k8s.CreatedJobs.SingleOrDefault(j => j.Metadata.Name == "tst-evt-42-external-source");
        Assert.IsNotNull(external, "External events need their source container started");
        var container = external.Spec.Template.Spec.Containers[0];
        Assert.AreEqual("bigmission/redmist-external:9.9.9", container.Image);
        Assert.AreEqual("70m", container.Resources.Requests["cpu"].ToString());
        Assert.AreEqual("600Mi", container.Resources.Limits["memory"].ToString());
        // Falls back to the documented default when only some overrides are supplied.
        Assert.AreEqual("128Mi", container.Resources.Requests["memory"].ToString());
    }

    [TestMethod]
    public async Task EnsureEventJobsAsync_ExternalTimingSourceWithNoImageConfigured_SkipsExternalSourceJob()
    {
        var svc = CreateService();
        await SeedAsync(orgId: 7, "TST", controlLogType: "", eventId: 42, TimingSource.External);

        await svc.EnsureEventJobsAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 7 },
            k8s.Object, Namespace, k8s.Jobs, CancellationToken.None);

        CollectionAssert.AreEquivalent(
            new[] { "tst-evt-42-logger", "tst-evt-42-event-processor" },
            k8s.CreatedJobs.Select(j => j.Metadata.Name).ToArray());
    }

    /// <summary>
    /// A configured external-source image is cluster-wide; only the event's own timing source decides
    /// whether the job is wanted. Asserted as the whole job set rather than as the absence of one name,
    /// so a regression that stopped creating any jobs at all could not pass this.
    /// </summary>
    [TestMethod]
    public async Task EnsureEventJobsAsync_RelayTimingSourceWithImageConfigured_DoesNotCreateExternalSourceJob()
    {
        var svc = CreateService(new Dictionary<string, string?> { ["ExternalSource:Image"] = "bigmission/redmist-external" });
        await SeedAsync(orgId: 7, "TST", controlLogType: "", eventId: 42);

        await svc.EnsureEventJobsAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 7 },
            k8s.Object, Namespace, k8s.Jobs, CancellationToken.None);

        CollectionAssert.AreEquivalent(
            new[] { "tst-evt-42-logger", "tst-evt-42-event-processor" },
            k8s.CreatedJobs.Select(j => j.Metadata.Name).ToArray());
    }

    [TestMethod]
    public async Task EnsureEventJobsAsync_JobsAlreadyRunning_CreatesNothing()
    {
        var svc = CreateService();
        await SeedAsync(orgId: 7, "TST", controlLogType: "GoogleSheets", eventId: 42);
        k8s.Jobs = JobList(
            NewJob("tst-evt-42-control-log", 0, 0),
            NewJob("tst-evt-42-logger", 0, 0),
            NewJob("tst-evt-42-event-processor", 0, 0));

        await svc.EnsureEventJobsAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 7 },
            k8s.Object, Namespace, k8s.Jobs, CancellationToken.None);

        Assert.IsEmpty(k8s.CreatedJobs);
    }

    #endregion

    #region Expired event teardown

    [TestMethod]
    public async Task DisposeEventAsync_DeletesTheEventsJobsAndTheirServices()
    {
        var svc = CreateService();
        // Ids that are not prefixes of one another, so this covers the intended behavior only; the
        // prefix collision is pinned separately below.
        var jobs = JobList(
            NewJob("tst-evt-42-logger", 0, 0),
            NewJob("tst-evt-42-event-processor", 0, 0),
            NewJob("tst-evt-53-logger", 0, 0));

        await svc.DisposeEventAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 7 },
            k8s.Object, Namespace, jobs, CancellationToken.None);

        CollectionAssert.AreEquivalent(
            new[] { "tst-evt-42-logger", "tst-evt-42-event-processor" }, k8s.DeletedJobs);
        CollectionAssert.AreEquivalent(
            new[] { "tst-evt-42-logger-service", "tst-evt-42-event-processor-service" }, k8s.DeletedServices);
        Assert.IsTrue(k8s.RequestedNamespaces.All(n => n == Namespace),
            "Teardown must stay inside the orchestrator's own namespace");
    }

    /// <summary>
    /// Job ownership is matched on the "evt-{id}-" segment, not on "evt-{id}" as a bare substring.
    /// Without the trailing hyphen, retiring event 4 also matched "tst-evt-42-..." and
    /// "tst-evt-400-..." and deleted the jobs of events that may be mid-race.
    /// </summary>
    [TestMethod]
    public async Task DisposeEventAsync_EventIdIsAPrefixOfAnotherEventsId_LeavesThatOtherEventsJobsAlone()
    {
        var svc = CreateService();
        var jobs = JobList(
            NewJob("tst-evt-4-logger", 0, 0),
            NewJob("tst-evt-4-event-processor", 0, 0),
            NewJob("tst-evt-42-event-processor", 0, 0),
            NewJob("tst-evt-400-logger", 0, 0));

        await svc.DisposeEventAsync(new RelayConnectionEventEntry { EventId = 4, OrganizationId = 7 },
            k8s.Object, Namespace, jobs, CancellationToken.None);

        CollectionAssert.AreEquivalent(
            new[] { "tst-evt-4-logger", "tst-evt-4-event-processor" }, k8s.DeletedJobs,
            "Only event 4's own jobs may be deleted; events 42 and 400 are separate, possibly live, events.");
    }

    [TestMethod]
    [DataRow(4, "tst-evt-4-logger", true)]
    [DataRow(4, "tst-evt-42-logger", false)]
    [DataRow(4, "tst-evt-400-logger", false)]
    [DataRow(42, "tst-evt-42-event-processor", true)]
    [DataRow(42, "tst-evt-4-event-processor", false)]
    public void EventJobKey_MatchesTheEventsOwnJobsOnly(int eventId, string jobName, bool expected)
    {
        Assert.AreEqual(expected, jobName.Contains(OrchestrationService.EventJobKey(eventId)));
    }

    /// <summary>
    /// The orphan sweep is the more destructive matcher — it reaps jobs whose event is not live at
    /// all — so it has to use the same segment-aware key. With a bare "evt-{id}" substring, event 4
    /// being live kept event 42's and 400's orphans alive indefinitely.
    /// </summary>
    [TestMethod]
    public void IsOrphanedJob_LiveEventIdIsAPrefixOfTheJobsEventId_StillReapsTheOrphan()
    {
        int[] live = [4];

        Assert.IsFalse(OrchestrationService.IsOrphanedJob("tst-evt-4-logger", live), "event 4 is live");
        Assert.IsTrue(OrchestrationService.IsOrphanedJob("tst-evt-42-event-processor", live));
        Assert.IsTrue(OrchestrationService.IsOrphanedJob("tst-evt-400-logger", live));
    }

    [TestMethod]
    public void IsOrphanedJob_NoLiveEvents_ReapsEverything()
    {
        Assert.IsTrue(OrchestrationService.IsOrphanedJob("tst-evt-7-logger", []));
    }

    [TestMethod]
    public async Task DisposeEventAsync_RemovesRelayHeartbeatAndPerEventCacheKeys()
    {
        var svc = CreateService();

        await svc.DisposeEventAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 7 },
            k8s.Object, Namespace, JobList(), CancellationToken.None);

        cache.Verify(x => x.HashDeleteAsync(
            new RedisKey(Consts.RELAY_EVENT_CONNECTIONS),
            new RedisValue(string.Format(Consts.RELAY_HEARTBEAT, 42)),
            It.IsAny<CommandFlags>()), Times.Once);
        cache.Verify(x => x.KeyDeleteAsync(
            new RedisKey(string.Format(Consts.STATUS_EVENT_CONNECTIONS, 42)), It.IsAny<CommandFlags>()), Times.Once);
        cache.Verify(x => x.KeyDeleteAsync(
            new RedisKey(string.Format(Consts.EVENT_SERVICE_STATUSES, 42)), It.IsAny<CommandFlags>()), Times.Once);
        cache.Verify(x => x.KeyDeleteAsync(
            new RedisKey(string.Format(Consts.RELAY_MESSAGE_COUNTS, 42)), It.IsAny<CommandFlags>()), Times.Once);
    }

    [TestMethod]
    public async Task DisposeEventAsync_EventZero_DeletesNoJobs()
    {
        var svc = CreateService();

        await svc.DisposeEventAsync(new RelayConnectionEventEntry { EventId = 0, OrganizationId = 7 },
            k8s.Object, Namespace, JobList(NewJob("tst-evt-0-logger", 0, 0), NewJob("tst-evt-10-logger", 0, 0)), CancellationToken.None);

        Assert.IsEmpty(k8s.DeletedJobs);
        cache.Verify(x => x.HashDeleteAsync(
            new RedisKey(Consts.RELAY_EVENT_CONNECTIONS),
            new RedisValue(string.Format(Consts.RELAY_HEARTBEAT, 0)),
            It.IsAny<CommandFlags>()), Times.Once);
    }

    #region Stale relay entries

    private static readonly DateTime SweepNow = new(2026, 12, 4, 22, 0, 0, DateTimeKind.Utc);

    private static HashEntry Heartbeat(int eventId, DateTime at) =>
        new(string.Format(Consts.RELAY_HEARTBEAT, eventId),
            JsonSerializer.Serialize(new RelayConnectionEventEntry { EventId = eventId, ConnectionId = "c", OrganizationId = 1, Timestamp = at }));

    private static HashEntry Connection(string connectionId, DateTime connected, DateTime? lastHeartbeat) =>
        new(string.Format(Consts.RELAY_CONNECTION, connectionId),
            JsonSerializer.Serialize(new RelayConnectionStatus
            {
                ConnectionId = connectionId,
                ClientId = "relay-client",
                ConnectedTimestamp = connected,
                LastHeartbeat = lastHeartbeat,
            }));

    /// <summary>
    /// A relay left pointed at an event that was purged, archived, or never chosen (event 0) is left
    /// out of the current events, so the normal expiry never reaches its heartbeat.
    /// </summary>
    [TestMethod]
    public void FindStrandedHeartbeats_StaleHeartbeatForAnEventNotCurrent_IsStranded()
    {
        var entries = new[]
        {
            Heartbeat(495, SweepNow.AddDays(-40)),
            Heartbeat(0, SweepNow.AddMinutes(-11)),
            Connection("c", SweepNow.AddDays(-30), null),
        };

        var stranded = OrchestrationService.FindStrandedHeartbeats(entries, new HashSet<int>(), SweepNow);

        CollectionAssert.AreEquivalent(new[] { 495, 0 }, stranded.Select(s => s.EventId).ToArray());
    }

    /// <summary>An archived event a relay is still sending to is exactly what the operations page is for.</summary>
    [TestMethod]
    public void FindStrandedHeartbeats_FreshHeartbeatForAnEventNotCurrent_IsLeftAlone()
    {
        var entries = new[] { Heartbeat(537, SweepNow.AddMinutes(-9)) };

        Assert.IsEmpty(OrchestrationService.FindStrandedHeartbeats(entries, new HashSet<int>(), SweepNow));
    }

    /// <summary>A current event expires through the normal path, which must not see it twice.</summary>
    [TestMethod]
    public void FindStrandedHeartbeats_StaleHeartbeatForACurrentEvent_IsLeftToTheNormalExpiry()
    {
        var entries = new[] { Heartbeat(574, SweepNow.AddHours(-1)) };

        Assert.IsEmpty(OrchestrationService.FindStrandedHeartbeats(entries, new HashSet<int> { 574 }, SweepNow));
    }

    [TestMethod]
    public void FindStrandedHeartbeats_UnreadableOrMismatchedEntries_AreSkipped()
    {
        var mismatched = new HashEntry(string.Format(Consts.RELAY_HEARTBEAT, 1),
            JsonSerializer.Serialize(new RelayConnectionEventEntry { EventId = 2, Timestamp = SweepNow.AddDays(-1) }));
        var entries = new[] { new HashEntry(string.Format(Consts.RELAY_HEARTBEAT, 3), "not json"), mismatched };

        Assert.IsEmpty(OrchestrationService.FindStrandedHeartbeats(entries, new HashSet<int>(), SweepNow));
    }

    [TestMethod]
    public void FindStaleRelayConnections_PicksDeadAndUnreadableRecordsOnly()
    {
        var entries = new[]
        {
            Connection("live", SweepNow.AddHours(-30), SweepNow.AddSeconds(-5)),
            Connection("dead", SweepNow.AddHours(-2), SweepNow.AddMinutes(-11)),
            Connection("legacy-old", SweepNow.AddHours(-800), null),
            Connection("legacy-recent", SweepNow.AddHours(-71), null),
            new HashEntry(string.Format(Consts.RELAY_CONNECTION, "bad"), "not json"),
            Heartbeat(574, SweepNow.AddDays(-1)),
        };

        var stale = OrchestrationService.FindStaleRelayConnections(entries, SweepNow);

        CollectionAssert.AreEquivalent(
            new[]
            {
                string.Format(Consts.RELAY_CONNECTION, "dead"),
                string.Format(Consts.RELAY_CONNECTION, "legacy-old"),
                string.Format(Consts.RELAY_CONNECTION, "bad"),
            },
            stale.Select(s => s.ToString()).ToArray());
    }

    [TestMethod]
    public async Task RemoveStaleRelayConnectionsAsync_DeletesTheStaleFieldsInOneCall()
    {
        var svc = CreateService();
        var entries = new[]
        {
            Connection("live", SweepNow.AddHours(-1), SweepNow.AddSeconds(-5)),
            Connection("dead", SweepNow.AddHours(-800), null),
        };

        await svc.RemoveStaleRelayConnectionsAsync(entries, SweepNow);

        cache.Verify(x => x.HashDeleteAsync(
            new RedisKey(Consts.RELAY_EVENT_CONNECTIONS),
            It.Is<RedisValue[]>(v => v.Length == 1 && v[0] == string.Format(Consts.RELAY_CONNECTION, "dead")),
            It.IsAny<CommandFlags>()), Times.Once);
    }

    [TestMethod]
    public async Task RemoveStaleRelayConnectionsAsync_NothingStale_DeletesNothing()
    {
        var svc = CreateService();

        await svc.RemoveStaleRelayConnectionsAsync([Connection("live", SweepNow.AddHours(-1), SweepNow)], SweepNow);

        cache.Verify(x => x.HashDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()), Times.Never);
    }

    #endregion

    [TestMethod]
    public async Task DisposeEventAsync_JobDeleteFails_StillClearsTheCacheEntries()
    {
        var svc = CreateService();
        k8s.DeleteJobError = new InvalidOperationException("api server down");

        await svc.DisposeEventAsync(new RelayConnectionEventEntry { EventId = 42, OrganizationId = 7 },
            k8s.Object, Namespace, JobList(NewJob("tst-evt-42-logger", 0, 0)), CancellationToken.None);

        cache.Verify(x => x.KeyDeleteAsync(
            new RedisKey(string.Format(Consts.EVENT_SERVICE_STATUSES, 42)), It.IsAny<CommandFlags>()), Times.Once);
    }

    [TestMethod]
    public async Task SendPreshutdownNotificationAsync_PublishesTheExpiredEventIdsOnTheShutdownChannel()
    {
        var svc = CreateService();
        RedisChannel channel = default;
        RedisValue message = default;
        subscriber.Setup(x => x.PublishAsync(It.IsAny<RedisChannel>(), It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .Callback<RedisChannel, RedisValue, CommandFlags>((c, m, _) => { channel = c; message = m; })
            .ReturnsAsync(1);

        await svc.SendPreshutdownNotificationAsync([42, 43]);

        // Event processors listen on this channel and parse this payload, so both are a contract.
        Assert.AreEqual(Consts.EVENT_SHUTDOWN_SIGNAL, channel.ToString());
        CollectionAssert.AreEqual(new[] { 42, 43 }, JsonSerializer.Deserialize<int[]>(message.ToString()));
    }

    [TestMethod]
    public async Task SendPreshutdownNotificationAsync_PublishFails_DoesNotPropagate()
    {
        var svc = CreateService();
        subscriber.Setup(x => x.PublishAsync(It.IsAny<RedisChannel>(), It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "down"));

        await svc.SendPreshutdownNotificationAsync([42]);

        subscriber.Verify(x => x.PublishAsync(It.IsAny<RedisChannel>(), It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()),
            Times.Once);
    }

    #endregion

    #region Pod status publishing

    [TestMethod]
    public async Task PublishPodStatusesAsync_GroupsPodsByEventAndReportsEachContainer()
    {
        var svc = CreateService();
        var writes = CaptureStringSets();
        k8s.Pods = PodList(
            NewPod("42", "Running", "bigmission/redmist-event-processor:1.2.3"),
            NewPod("42", "Pending", "bigmission/redmist-event-logger:1.2.3"),
            NewPod("43", "Running", "bigmission/redmist-control-log:1.2.3"));

        await svc.PublishPodStatusesAsync(k8s.Object, Namespace, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { Namespace }, k8s.RequestedNamespaces);
        CollectionAssert.AreEqual(new[] { "event_id" }, k8s.PodListLabelSelectors,
            "Only event pods should be listed; without the selector every pod in the namespace is scanned");
        Assert.HasCount(2, writes);
        var event42 = JsonSerializer.Deserialize<List<ServiceStatus>>(writes[string.Format(Consts.EVENT_SERVICE_STATUSES, "42")])!;
        Assert.HasCount(2, event42);
        Assert.AreEqual("redmist-event-processor", event42[0].ServiceName);
        Assert.AreEqual("Running", event42[0].Status);
        Assert.AreEqual("redmist-event-logger", event42[1].ServiceName);
        Assert.AreEqual("Pending", event42[1].Status);

        var event43 = JsonSerializer.Deserialize<List<ServiceStatus>>(writes[string.Format(Consts.EVENT_SERVICE_STATUSES, "43")])!;
        Assert.HasCount(1, event43);
        Assert.AreEqual("redmist-control-log", event43[0].ServiceName);
    }

    [TestMethod]
    public async Task PublishPodStatusesAsync_PodWithNoStatus_ReportsUnknown()
    {
        var svc = CreateService();
        var writes = CaptureStringSets();
        var pod = NewPod("42", "Running", "bigmission/redmist-event-processor:1.2.3");
        pod.Status = null;
        k8s.Pods = PodList(pod);

        await svc.PublishPodStatusesAsync(k8s.Object, Namespace, CancellationToken.None);

        var statuses = JsonSerializer.Deserialize<List<ServiceStatus>>(writes[string.Format(Consts.EVENT_SERVICE_STATUSES, "42")])!;
        Assert.AreEqual("Unknown", statuses[0].Status);
    }

    [TestMethod]
    public async Task PublishPodStatusesAsync_PodWithoutEventLabel_IsIgnored()
    {
        var svc = CreateService();
        var writes = CaptureStringSets();
        var unlabeled = NewPod("42", "Running", "bigmission/redmist-event-processor:1.2.3");
        unlabeled.Metadata.Labels = new Dictionary<string, string> { ["app"] = "something-else" };
        k8s.Pods = PodList(unlabeled);

        await svc.PublishPodStatusesAsync(k8s.Object, Namespace, CancellationToken.None);

        Assert.IsEmpty(writes);
    }

    #region Site pod health

    private static readonly DateTime PodsAsOf = new(2026, 9, 1, 15, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Shared services carry no event label, and they are half of what the operations page is for,
    /// so this list - unlike the per-event one - has no label selector.
    /// </summary>
    [TestMethod]
    public async Task PublishSitePodHealthAsync_ListsEveryPodAndWritesOneReportWithAOneMinuteExpiry()
    {
        var svc = CreateService();
        var writes = new Dictionary<string, (string Value, Expiration Expiry)>();
        cache.Setup(x => x.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<Expiration>(),
                It.IsAny<ValueCondition>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>(
                (key, value, expiry, _, _) => writes[key.ToString()] = (value.ToString(), expiry))
            .ReturnsAsync(true);
        k8s.Pods = PodList(
            HealthyPod("tst-evt-42-event-processor-abcde", eventId: 42, app: "tst-evt-42-event-processor"),
            SharedPod("redmist-status-api-7d9f8c-x1y2z", "redmist-status-api"));

        await svc.PublishSitePodHealthAsync(k8s.Object, Namespace, PodsAsOf, CancellationToken.None);

        CollectionAssert.AreEqual(new string?[] { null }, k8s.PodListLabelSelectors,
            "Every pod in the namespace has to be listed, shared services included");
        Assert.IsTrue(writes.ContainsKey(Consts.SITE_POD_HEALTH));
        Assert.AreEqual((Expiration)TimeSpan.FromMinutes(1), writes[Consts.SITE_POD_HEALTH].Expiry);
        var report = JsonSerializer.Deserialize<SitePodHealth>(writes[Consts.SITE_POD_HEALTH].Value, SitePodHealth.JsonOptions)!;
        Assert.AreEqual(PodsAsOf, report.AsOfUtc);
        Assert.HasCount(2, report.Pods);
        Assert.AreEqual(42, report.Pods[0].EventId, "Event pods first, by event.");
        Assert.IsNull(report.Pods[1].EventId);
    }

    [TestMethod]
    public void MapPodHealth_AHealthyEventPod()
    {
        var pod = HealthyPod("tst-evt-42-logger-abcde", eventId: 42, app: "tst-evt-42-logger");

        var health = OrchestrationService.MapPodHealth(pod);

        Assert.AreEqual("tst-evt-42-logger-abcde", health.PodName);
        Assert.AreEqual(Namespace, health.Namespace);
        Assert.AreEqual(42, health.EventId);
        Assert.AreEqual(7, health.OrganizationId);
        Assert.AreEqual("tst-evt-42-logger", health.AppName);
        Assert.AreEqual("redmist-event-logger", health.ServiceName);
        Assert.AreEqual("Running", health.Phase);
        Assert.IsTrue(health.Ready);
        Assert.AreEqual(1, health.ReadyContainers);
        Assert.AreEqual(1, health.TotalContainers);
        Assert.AreEqual(0, health.RestartCount);
        Assert.IsNull(health.WaitingReason);
        Assert.IsNull(health.LastTerminatedReason);
        Assert.AreEqual(PodsAsOf.AddHours(-1), health.StartedUtc);
        Assert.AreEqual(DateTimeKind.Utc, health.StartedUtc!.Value.Kind);
        Assert.AreEqual("node-a", health.NodeName);
        Assert.IsFalse(health.Deleting);
    }

    /// <summary>
    /// The case the page exists to catch: a pod that is "Running" by phase while its container is in
    /// a crash loop after being killed for memory. Phase alone - all the relay's statuses carry - says
    /// nothing is wrong.
    /// </summary>
    [TestMethod]
    public void MapPodHealth_ACrashLoopingContainer_ReportsWhyAndHowOften()
    {
        var pod = HealthyPod("tst-evt-42-event-processor-abcde", eventId: 42, app: "tst-evt-42-event-processor");
        var finished = PodsAsOf.AddMinutes(-2);
        pod.Status.ContainerStatuses[0] = new V1ContainerStatus
        {
            Name = "c", Image = "img", ImageID = "id", Ready = false, RestartCount = 5,
            State = new V1ContainerState { Waiting = new V1ContainerStateWaiting { Reason = "CrashLoopBackOff" } },
            LastState = new V1ContainerState
            {
                Terminated = new V1ContainerStateTerminated { Reason = "OOMKilled", ExitCode = 137, FinishedAt = finished },
            },
        };

        var health = OrchestrationService.MapPodHealth(pod);

        Assert.AreEqual("Running", health.Phase);
        Assert.IsFalse(health.Ready);
        Assert.AreEqual(0, health.ReadyContainers);
        Assert.AreEqual(5, health.RestartCount);
        Assert.AreEqual("CrashLoopBackOff", health.WaitingReason);
        Assert.AreEqual("OOMKilled", health.LastTerminatedReason);
        Assert.AreEqual(finished, health.LastTerminatedUtc);
    }

    [TestMethod]
    public void MapPodHealth_RestartsAreSummedAndReadyMeansEveryContainer()
    {
        var pod = SharedPod("redmist-relay-api-1", "redmist-relay-api");
        pod.Spec.Containers.Add(new V1Container { Name = "sidecar", Image = "envoy:1" });
        pod.Status.ContainerStatuses =
        [
            new V1ContainerStatus { Name = "c", Image = "img", ImageID = "id", Ready = true, RestartCount = 2 },
            new V1ContainerStatus { Name = "sidecar", Image = "img", ImageID = "id", Ready = false, RestartCount = 1 },
        ];

        var health = OrchestrationService.MapPodHealth(pod);

        Assert.IsFalse(health.Ready);
        Assert.AreEqual(1, health.ReadyContainers);
        Assert.AreEqual(2, health.TotalContainers);
        Assert.AreEqual(3, health.RestartCount);
    }

    /// <summary>A pod moments old has a spec and nothing else, and must still map.</summary>
    [TestMethod]
    public void MapPodHealth_APodWithNoStatusYet_IsUnknownAndNotReady()
    {
        var pod = HealthyPod("tst-evt-42-logger-abcde", eventId: 42, app: "tst-evt-42-logger");
        pod.Status = null;
        pod.Spec.NodeName = null;

        var health = OrchestrationService.MapPodHealth(pod);

        Assert.AreEqual("Unknown", health.Phase);
        Assert.IsFalse(health.Ready);
        Assert.AreEqual(1, health.TotalContainers);
        Assert.IsNull(health.StartedUtc);
        Assert.IsNull(health.NodeName);
    }

    [TestMethod]
    public void MapPodHealth_AStuckInitContainer_IsTheWaitingReason()
    {
        var pod = SharedPod("redis-0", "redis");
        pod.Status.ContainerStatuses = [];
        pod.Status.InitContainerStatuses =
        [
            new V1ContainerStatus
            {
                Name = "init", Image = "img", ImageID = "id", Ready = false,
                State = new V1ContainerState { Waiting = new V1ContainerStateWaiting { Reason = "ImagePullBackOff" } },
            },
        ];

        Assert.AreEqual("ImagePullBackOff", OrchestrationService.MapPodHealth(pod).WaitingReason);
    }

    [TestMethod]
    public void MapPodHealth_ASharedServicePod_HasNoEventAndIsNamedByItsLabelOrOwner()
    {
        var labeled = SharedPod("redmist-status-api-7d9f8c-x1y2z", "redmist-status-api");
        var unlabeled = SharedPod("mystery-1", app: null);
        unlabeled.Metadata.OwnerReferences = [new V1OwnerReference { Kind = "ReplicaSet", Name = "mystery-7d9f8c", ApiVersion = "apps/v1", Uid = "u" }];
        var deleting = SharedPod("redmist-relay-api-1", "redmist-relay-api");
        deleting.Metadata.DeletionTimestamp = PodsAsOf;

        Assert.IsNull(OrchestrationService.MapPodHealth(labeled).EventId);
        Assert.AreEqual("redmist-status-api", OrchestrationService.MapPodHealth(labeled).AppName);
        Assert.AreEqual("mystery-7d9f8c", OrchestrationService.MapPodHealth(unlabeled).AppName);
        Assert.IsTrue(OrchestrationService.MapPodHealth(deleting).Deleting);
    }

    /// <summary>
    /// An event job with no pod shows up in no pod list at all, which is why it is reported on its
    /// own. One whose pod exists - found by owner or by label - is not.
    /// </summary>
    [TestMethod]
    public void BuildSitePodHealth_ReportsEventJobsThatHaveNoPod()
    {
        var owned = HealthyPod("tst-evt-42-logger-abcde", eventId: 42, app: null);
        owned.Metadata.OwnerReferences = [new V1OwnerReference { Kind = "Job", Name = "tst-evt-42-logger", ApiVersion = "batch/v1", Uid = "u" }];
        var labeled = HealthyPod("tst-evt-42-event-processor-abcde", eventId: 42, app: "tst-evt-42-event-processor");
        var jobs = new[]
        {
            EventJob("tst-evt-42-logger", 42),
            EventJob("tst-evt-42-event-processor", 42),
            EventJob("tst-evt-42-control-log", 42),
            EventJob("tst-evt-43-logger", 43),
        };

        var report = OrchestrationService.BuildSitePodHealth([owned, labeled], jobs, PodsAsOf);

        CollectionAssert.AreEqual(new[] { "tst-evt-42-control-log", "tst-evt-43-logger" },
            report.MissingJobs.Select(j => j.JobName).ToArray());
        Assert.AreEqual(42, report.MissingJobs[0].EventId);
        Assert.AreEqual("control-log", report.MissingJobs[0].Role);
        Assert.AreEqual("logger", report.MissingJobs[1].Role);
    }

    /// <summary>
    /// A job being deleted has had its pods removed first by foreground deletion, and a job created
    /// moments ago has no pod yet. Neither is a fault; a job past the grace period with no pod is.
    /// </summary>
    [TestMethod]
    public void BuildSitePodHealth_JobsBeingDeletedOrJustCreated_AreNotReportedMissing()
    {
        var deleting = EventJob("tst-evt-42-logger", 42);
        deleting.Metadata.DeletionTimestamp = PodsAsOf.AddSeconds(-1);
        deleting.Metadata.CreationTimestamp = PodsAsOf.AddHours(-1);
        var young = EventJob("tst-evt-42-event-processor", 42);
        young.Metadata.CreationTimestamp = PodsAsOf.AddSeconds(-2);
        var old = EventJob("tst-evt-42-control-log", 42);
        old.Metadata.CreationTimestamp = PodsAsOf - OrchestrationService.MissingJobGracePeriod - TimeSpan.FromSeconds(1);

        var report = OrchestrationService.BuildSitePodHealth([], [deleting, young, old], PodsAsOf);

        CollectionAssert.AreEqual(new[] { "tst-evt-42-control-log" }, report.MissingJobs.Select(j => j.JobName).ToArray());
    }

    /// <summary>The DTO the orchestrator writes is the DTO event management reads, field for field.</summary>
    [TestMethod]
    public void SitePodHealth_RoundTripsThroughTheSharedOptions()
    {
        var pod = HealthyPod("tst-evt-42-logger-abcde", eventId: 42, app: "tst-evt-42-logger");
        var report = OrchestrationService.BuildSitePodHealth([pod], [EventJob("tst-evt-43-logger", 43)], PodsAsOf);

        var json = JsonSerializer.Serialize(report, SitePodHealth.JsonOptions);
        var back = JsonSerializer.Deserialize<SitePodHealth>(json, SitePodHealth.JsonOptions)!;

        Assert.AreEqual(json, JsonSerializer.Serialize(back, SitePodHealth.JsonOptions));
        Assert.AreEqual(DateTimeKind.Utc, back.Pods[0].StartedUtc!.Value.Kind);
        Assert.Contains("\"podName\"", json);
    }

    private static V1Pod HealthyPod(string name, int eventId, string? app)
    {
        var labels = new Dictionary<string, string> { ["event_id"] = eventId.ToString(), ["organization_id"] = "7" };
        if (app != null)
        {
            labels["app"] = app;
        }

        return new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = Namespace, Labels = labels },
            Spec = new V1PodSpec
            {
                NodeName = "node-a",
                Containers = [new V1Container { Name = "c", Image = "bigmission/redmist-event-logger:1.2.3" }],
            },
            Status = new V1PodStatus
            {
                Phase = "Running",
                StartTime = PodsAsOf.AddHours(-1),
                ContainerStatuses = [new V1ContainerStatus { Name = "c", Image = "img", ImageID = "id", Ready = true, RestartCount = 0 }],
            },
        };
    }

    private static V1Pod SharedPod(string name, string? app) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = name,
            NamespaceProperty = Namespace,
            Labels = app == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["app"] = app },
        },
        Spec = new V1PodSpec { Containers = [new V1Container { Name = "c", Image = "bigmission/" + (app ?? "x") + ":2.0" }] },
        Status = new V1PodStatus
        {
            Phase = "Running",
            ContainerStatuses = [new V1ContainerStatus { Name = "c", Image = "img", ImageID = "id", Ready = true }],
        },
    };

    private static V1Job EventJob(string name, int eventId) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Labels = new Dictionary<string, string> { ["event_id"] = eventId.ToString() } },
    };

    #endregion


    private Dictionary<string, string> CaptureStringSets()
    {
        var writes = new Dictionary<string, string>();
        cache.Setup(x => x.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<Expiration>(),
                It.IsAny<ValueCondition>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>(
                (key, value, _, _, _) => writes[key.ToString()] = value.ToString())
            .ReturnsAsync(true);
        return writes;
    }

    #endregion

    #region Pure helpers

    [TestMethod]
    [DataRow("bigmission/redmist-event-processor:1.2.3", "redmist-event-processor")]
    [DataRow("bigmission/redmist-event-processor", "redmist-event-processor")]
    [DataRow("redmist-event-processor:latest", "redmist-event-processor")]
    [DataRow("redmist-event-processor", "redmist-event-processor")]
    [DataRow("registry.example.com/team/redmist-control-log:2.0", "redmist-control-log")]
    public void ExtractServiceName_StripsRegistryAndTag(string image, string expected)
    {
        Assert.AreEqual(expected, OrchestrationService.ExtractServiceName(image));
    }

    [TestMethod]
    [DataRow("timing-dev", "rmkeys-dev")]
    [DataRow("timing-test", "rmkeys-test")]
    [DataRow("timing-prod", "rmkeys")]
    [DataRow("default", "rmkeys")]
    public void ResolveKeyName_PicksSecretForEnvironment(string ns, string expected)
    {
        Assert.AreEqual(expected, OrchestrationService.ResolveKeyName(ns));
    }

    #endregion

    #region Builders

    private static V1JobList JobList(params V1Job[] jobs) => new() { Items = jobs };

    private static V1Job NewJob(string name, int succeeded, int failed) => new()
    {
        Metadata = new V1ObjectMeta { Name = name },
        Status = new V1JobStatus { Succeeded = succeeded, Failed = failed }
    };

    private static V1PodList PodList(params V1Pod[] pods) => new() { Items = pods };

    private static V1Pod NewPod(string eventId, string phase, string image) => new()
    {
        Metadata = new V1ObjectMeta { Labels = new Dictionary<string, string> { ["event_id"] = eventId } },
        Spec = new V1PodSpec { Containers = [new V1Container { Name = "c", Image = image }] },
        Status = new V1PodStatus { Phase = phase }
    };

    #endregion
}
