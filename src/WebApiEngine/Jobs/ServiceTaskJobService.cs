using Model;
using StorageSystem;
using WebApiEngine.BusinessLogic;
using Variables = System.Dynamic.ExpandoObject;

namespace WebApiEngine.Jobs;

/// <summary>
/// Vergabe und Rueckmeldung von Auftraegen an externe Worker.
///
/// Die Vergabe ist in der Ablage atomar. Zusaetzlich laeuft jede Zustandsaenderung eines
/// Auftrags in diesem Prozess unter einer Sperre und liest den Auftrag dabei neu: Waere der
/// Abschluss davon ausgenommen, koennte ein Worker mit abgelaufener Frist noch abschliessen,
/// waehrend ein zweiter denselben Auftrag bereits uebernommen hat, und ein Service-Task mit
/// Seiteneffekt liefe doppelt.
/// </summary>
public sealed class ServiceTaskJobService(
    ITransactionalStorageProvider storageProvider,
    BpmnBusinessLogic businessLogic,
    TimeProvider timeProvider,
    ILogger<ServiceTaskJobService> logger)
{
    private readonly SemaphoreSlim _assignmentLock = new(1, 1);

    /// <summary>
    /// Bildet den Sperrinhaber. Er enthaelt die authentifizierte Person, nicht nur die frei
    /// gewaehlte Worker-Kennung aus dem Anfragekoerper: Sonst genuegte ein geratener Name, um
    /// die Sperre eines fremden Workers zu bedienen.
    /// </summary>
    public static string BuildLockOwner(Guid userId, string workerId) => $"{userId:N}:{workerId}";

    public async Task<IReadOnlyList<ServiceTaskJob>> FetchAndLock(
        string type,
        Guid userId,
        string workerId,
        int maxJobs,
        TimeSpan lockDuration)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var lockOwner = BuildLockOwner(userId, workerId);

        await _assignmentLock.WaitAsync();
        try
        {
            using var storage = storageProvider.GetTransactionalStorage();
            var claimed = await storage.ServiceTaskStorage.ClaimJobs(type, lockOwner, now, now.Add(lockDuration), maxJobs);
            storage.CommitChanges();

            if (claimed.Count > 0)
            {
                // Typ und Worker-Kennung stammen aus Eingaben. Sie werden bewusst nicht
                // protokolliert; Job- und Benutzerkennung genuegen zur Korrelation.
                logger.LogInformation(
                    "{Count} Auftraege an Benutzer {WorkerUserId} vergeben.",
                    claimed.Count,
                    userId);
            }

            return claimed;
        }
        finally
        {
            _assignmentLock.Release();
        }
    }

    /// <summary>
    /// Nimmt das Ergebnis entgegen. Der Auftrag muss diesem Worker im Moment des Abschlusses
    /// noch gehoeren; sonst hat inzwischen ein anderer uebernommen.
    /// </summary>
    public async Task<JobOperationResult> Complete(Guid jobId, Guid userId, string workerId, Variables? variables)
    {
        var lockOwner = BuildLockOwner(userId, workerId);

        await _assignmentLock.WaitAsync();
        try
        {
            var (job, problem) = await LoadOwnJob(jobId, lockOwner);
            if (problem is not null)
            {
                return problem.Value;
            }

            try
            {
                await businessLogic.CompleteServiceTaskJob(job!, variables, userId);
                return JobOperationResult.Ok;
            }
            catch (ServiceTaskLeaseLostException)
            {
                // Ein zweiter API-Prozess war zwischen Besitzpruefung und Instanzsperre
                // schneller. Der Worker soll den Auftrag erneut abholen, nicht wiederholen.
                using var storage = storageProvider.GetTransactionalStorage();
                return await ClassifyMissingJob(storage, jobId);
            }
        }
        finally
        {
            _assignmentLock.Release();
        }
    }

    /// <summary>
    /// Nimmt einen fachlichen Fehler entgegen. Besitz- und Leaseregeln sind dieselben wie beim
    /// Abschluss: Wer den Auftrag im Moment der Meldung nicht mehr haelt, aendert nichts.
    /// </summary>
    public async Task<JobOperationResult> ThrowError(
        Guid jobId,
        Guid userId,
        string workerId,
        string errorCode,
        string? errorMessage,
        Variables? variables)
    {
        var lockOwner = BuildLockOwner(userId, workerId);

        await _assignmentLock.WaitAsync();
        try
        {
            var (job, problem) = await LoadOwnJob(jobId, lockOwner);
            if (problem is not null)
            {
                return problem.Value;
            }

            try
            {
                await businessLogic.ThrowServiceTaskJobError(job!, errorCode, errorMessage, variables);
            }
            catch (ServiceTaskLeaseLostException)
            {
                // Wie beim Abschluss: Ein zweiter API-Prozess war schneller.
                using var storage = storageProvider.GetTransactionalStorage();
                return await ClassifyMissingJob(storage, jobId);
            }

            // Der Fehlercode ist eine Eingabe des Workers und bleibt deshalb aus dem Log heraus;
            // Auftrags- und Benutzerkennung genuegen zur Korrelation.
            logger.LogInformation(
                "Auftrag {JobId} hat einen fachlichen BPMN-Fehler gemeldet.",
                jobId);

            return JobOperationResult.Ok;
        }
        finally
        {
            _assignmentLock.Release();
        }
    }

    /// <summary>
    /// Verlaengert eine laufende Lease vom vertrauenswuerdigen Serverzeitpunkt aus. Die Ablage
    /// prueft Besitzer und Ablauf atomar; die Prozesssperre haelt den lokalen Complete-/Fail-
    /// Pfad waehrenddessen fern.
    /// </summary>
    public async Task<JobLeaseRenewalOutcome> RenewLease(
        Guid jobId,
        Guid userId,
        string workerId,
        TimeSpan lockDuration)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var lockOwner = BuildLockOwner(userId, workerId);

        await _assignmentLock.WaitAsync();
        try
        {
            using var storage = storageProvider.GetTransactionalStorage();
            var job = await storage.ServiceTaskStorage.RenewJobLease(
                jobId,
                lockOwner,
                now,
                now.Add(lockDuration));
            if (job is null)
            {
                return new JobLeaseRenewalOutcome(
                    await ClassifyMissingJob(storage, jobId),
                    null);
            }

            storage.CommitChanges();
            return new JobLeaseRenewalOutcome(JobOperationResult.Ok, job);
        }
        finally
        {
            _assignmentLock.Release();
        }
    }

    /// <summary>
    /// Meldet einen Fehlschlag. Bleiben Versuche uebrig, wird der Auftrag nach einer Wartezeit
    /// wieder vergeben; sonst bleibt er liegen und wartet auf einen Eingriff, statt still zu
    /// verschwinden.
    /// </summary>
    public async Task<JobOperationResult> Fail(
        Guid jobId,
        Guid userId,
        string workerId,
        string? errorMessage,
        int? remainingRetries,
        TimeSpan retryBackoff)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var lockOwner = BuildLockOwner(userId, workerId);

        await _assignmentLock.WaitAsync();
        try
        {
            using var storage = storageProvider.GetTransactionalStorage();
            var job = await storage.ServiceTaskStorage.GetLockedJob(jobId, lockOwner, now);
            if (job is null)
            {
                return await ClassifyMissingJob(storage, jobId);
            }

            // Dieselbe Sperrreihenfolge wie bei jedem Engine-Schreiber: erst die Instanz, dann
            // die Zeilen des Auftrags. Ohne sie koennte ein zweiter API-Prozess den Auftrag
            // gerade abschliessen, und der hier geschriebene Fehlversuch liesse ihn danach
            // wieder in der Warteschlange auferstehen.
            await storage.InstanceStorage.LockForMutation(job.ProcessInstanceId);
            job = await storage.ServiceTaskStorage.GetLockedJob(jobId, lockOwner, now);
            if (job is null)
            {
                return await ClassifyMissingJob(storage, jobId);
            }

            // Der Worker darf die Zahl der Versuche senken, nicht erhoehen: Sonst koennte ein
            // fehlerhafter Worker sich selbst unbegrenzt viele Anlaeufe verschaffen.
            var proposed = remainingRetries ?? job.Retries - 1;
            job.Retries = Math.Clamp(proposed, 0, job.Retries - 1);
            job.LastErrorMessage = errorMessage;
            job.LockedBy = null;
            job.LockedUntil = null;
            job.RetryAt = job.Retries > 0 ? now.Add(retryBackoff) : null;

            await storage.ServiceTaskStorage.SaveJob(job);
            storage.CommitChanges();

            // Die vollstaendige Worker-Meldung bleibt in der geschuetzten Betriebssicht.
            // Freitext gehoert weder wegen Log-Forging noch wegen Datenminimierung ins Log.
            logger.LogWarning(
                "Auftrag {JobId} gescheitert ({Retries} Versuche verbleiben).",
                job.Id,
                job.Retries);

            return JobOperationResult.Ok;
        }
        finally
        {
            _assignmentLock.Release();
        }
    }

    /// <summary>
    /// Gibt einen liegen gebliebenen Auftrag wieder frei. Das ist eine Betriebshandlung, keine
    /// Worker-Rueckmeldung: Es gibt keine Sperre zu pruefen, denn der Auftrag gehoert gerade
    /// niemandem.
    ///
    /// Laeuft unter derselben Vergabesperre wie Abholen und Zurueckmelden, damit zwischen der
    /// Vorbedingung und dem Schreiben kein Worker denselben Auftrag uebernimmt. Ueber den frei
    /// gewordenen Auftrag benachrichtigt derselbe Hintergrunddienst, der auch neue Auftraege
    /// meldet — er sieht ihn beim naechsten Durchgang wieder als verfuegbar.
    /// </summary>
    public async Task<JobRetryResult> Retry(Guid jobId, Guid userId, int retries, Variables? corrections)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        await _assignmentLock.WaitAsync();
        try
        {
            var result = await businessLogic.RetryServiceTaskJob(jobId, retries, corrections, userId, now);
            if (result == JobRetryResult.Ok)
            {
                // Die korrigierten Werte bleiben aus dem Log heraus; Auftrag, Person und die Zahl
                // der Versuche genuegen, um eine Freigabe spaeter zuzuordnen.
                logger.LogInformation(
                    "Auftrag {JobId} von Benutzer {OperatorUserId} mit {Retries} Versuchen erneut freigegeben.",
                    jobId,
                    userId,
                    retries);
            }

            return result;
        }
        finally
        {
            _assignmentLock.Release();
        }
    }

    public async Task<IReadOnlyList<ServiceTaskJob>> GetAll()
    {
        using var storage = storageProvider.GetTransactionalStorage();
        return (await storage.ServiceTaskStorage.GetJobs()).OrderBy(job => job.CreatedAt).ToList();
    }

    private async Task<(ServiceTaskJob? Job, JobOperationResult? Problem)> LoadOwnJob(Guid jobId, string lockOwner)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        using var storage = storageProvider.GetTransactionalStorage();

        var job = await storage.ServiceTaskStorage.GetLockedJob(jobId, lockOwner, now);
        if (job is not null)
        {
            return (job, null);
        }

        return (null, await ClassifyMissingJob(storage, jobId));
    }

    /// <summary>
    /// Trennt "gibt es nicht" von "gehoert gerade jemand anderem". Der Unterschied sagt dem
    /// Worker, ob er den Auftrag vergessen oder ihn erneut abholen soll.
    /// </summary>
    private async Task<JobOperationResult> ClassifyMissingJob(ITransactionalStorage storage, Guid jobId)
    {
        var existing = await storage.ServiceTaskStorage.GetJob(jobId);
        if (existing is null)
        {
            return JobOperationResult.NotFound;
        }

        return existing.LockedUntil is null || existing.LockedUntil <= timeProvider.GetUtcNow().UtcDateTime
            ? JobOperationResult.LockExpired
            : JobOperationResult.NotLockedByWorker;
    }
}

public enum JobOperationResult
{
    Ok,
    NotFound,
    NotLockedByWorker,
    LockExpired
}

/// <summary>Ergebnis einer Lease-Verlaengerung samt neuem, serverseitigem Ablaufzeitpunkt.</summary>
public sealed record JobLeaseRenewalOutcome(JobOperationResult Status, ServiceTaskJob? Job);
