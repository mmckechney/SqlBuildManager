using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Processor;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging;
using SqlBuildManager.Interfaces.Console;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ccS = SqlBuildManager.Console.CloudStorage;
using ccR = SqlBuildManager.Console.Relay;
using Azure.ResourceManager.EventHubs;
using Azure.ResourceManager.EventHubs.Models;
using Azure.ResourceManager.Resources;
using SqlBuildManager.Console.Arm;
using System.Runtime.CompilerServices;

namespace SqlBuildManager.Console.Events
{
    public class EventManager : IDisposable
    {
        private static ILogger log = SqlBuildManager.Logging.ApplicationLogging.CreateLogger(System.Reflection.MethodBase.GetCurrentMethod()!.DeclaringType!);
        private string eventHubconnectionString = "";
        private string storageAccountName = "";
        private string storageAccountKey = "";
        private string jobName = "";
        private string eventHubResourceGroup = "";
        private string eventHubSubscription = "";
        private string consumerGroup = EventHubConsumerClient.DefaultConsumerGroupName;
        private DateTime utcMonitorStart = DateTime.UtcNow.AddMinutes(-5);
        private string eventhubNamespace = "";
        private string eventHub = string.Empty;
        private string eventHubCheckpointContainer = "eventhubcheckpoint";
        internal const string EmulatorConsumerGroupName = "cg1";



        private int skippedEvents = 0;
        private int databaseCommitMessages = 0;
        private int databaseErrorMessages = 0;
        private int eventsScanned = 0;
        private int workersCompleted = 0;
        private readonly object eventStateLock = new();
        private bool customConsumerGroupCreated = false;
        private bool consumerGroupInitialized = false;
        private HashSet<string> committedDbs = new();
        private HashSet<string> errorDbs = new();
 
        

        public bool HasEventMonitorClientError { get; set; } = false;


        private void IncrementDatabaseCommitMessages()
        {
            Interlocked.Increment(ref databaseCommitMessages);
        }
        private void IncrementDatabaseErrorsMessages()
        {
            Interlocked.Increment(ref databaseErrorMessages);
        }
        private void IncrementWorkerCompletedMessages()
        {
            Interlocked.Increment(ref workersCompleted);
        }
        private void IncrementEventsScanned()
        {
            Interlocked.Increment(ref eventsScanned);
        }
        public bool StreamEvents { get; set; } = false;

        public EventManager(string eventHubconnectionString, string eventHubSubscription, string eventHubResourceGroup, string storageAccountName, string storageAccountKey, string jobName)
        {
            this.eventHubconnectionString = eventHubconnectionString;
            this.jobName = jobName;
            this.storageAccountName = storageAccountName;
            this.storageAccountKey = storageAccountKey;
            this.eventHubResourceGroup = eventHubResourceGroup;
            this.eventHubSubscription = eventHubSubscription;
        }

        private BlobContainerClient _blobClient = null!;
        private BlobContainerClient BlobClient
        {
            get
            {
                if (_blobClient == null)
                {
                    _blobClient = ccS.StorageManager.GetBlobContainerClient(storageAccountName, storageAccountKey, this.eventHubCheckpointContainer);
                }
                return _blobClient;
            }
        }

        private EventProcessorClient _eventClient = null!;
        private EventHubConsumerClient _eventConsumerClient = null!;
        private ccR.RelayProxyClient _eventRelayClient = null!;
        private string _eventRelaySessionId = string.Empty;
        private EventProcessorClient EventClient
        {
            get
            {

                if (_eventClient == null)
                {
                    (string namespaceName, string hubName) = GetEventHubNamespaceAndName(eventHubconnectionString);
                    this.eventhubNamespace = namespaceName;
                    this.eventHub = hubName;

                    this.consumerGroup = IsEventHubEmulatorConnectionString(eventHubconnectionString)
                        ? EmulatorConsumerGroupName
                        : CreateCustomConsumerGroup(eventHubSubscription, eventHubResourceGroup, namespaceName, hubName, this.jobName);
                    consumerGroupInitialized = true;
                    if (this.consumerGroup != EventHubConsumerClient.DefaultConsumerGroupName) this.eventHubCheckpointContainer = this.consumerGroup.ToLower().Trim();

                    if (ConnectionStringValidator.IsEventHubConnectionString(eventHubconnectionString))
                    {
                        _eventClient = new EventProcessorClient(BlobClient, this.consumerGroup, eventHubconnectionString);
                    }
                    else
                    {
                        _eventClient = new EventProcessorClient(BlobClient, this.consumerGroup, $"{namespaceName}.servicebus.windows.net", hubName, Aad.AadHelper.TokenCredential);
                    }

                    _eventClient.ProcessEventAsync += ProcessEventHandler;
                    _eventClient.ProcessErrorAsync += ProcessErrorHandler;
                    //Tip to future self.. don't checkpoint the handler, use the time stamp.
                    //This is in case there are more than one instance of the app running at the same time
                    _eventClient.PartitionInitializingAsync += InitializeEventHandler;
                }
                return _eventClient;
            }
        }
        public static (string, string) GetEventHubNamespaceAndName(string input)
        { 
            if(ConnectionStringValidator.IsEventHubConnectionString(input))
            {
                // Azure uses <namespace>.servicebus.windows.net, while the local
                // Event Hubs emulator uses a host such as eventhubs-emulator:5672.
                // Parse fields independently so both formats (and field ordering)
                // are accepted.
                var fields = input.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => part.Split('=', 2))
                    .Where(part => part.Length == 2)
                    .ToDictionary(part => part[0].Trim(), part => part[1].Trim(),
                        StringComparer.OrdinalIgnoreCase);
                var endpoint = fields["Endpoint"].TrimEnd('/');
                var host = endpoint.StartsWith("sb://", StringComparison.OrdinalIgnoreCase)
                    ? endpoint.Substring("sb://".Length)
                    : endpoint;
                host = host.Split('/')[0];
                var name = host.EndsWith(".servicebus.windows.net", StringComparison.OrdinalIgnoreCase)
                    ? host.Split('.')[0]
                    : host;
                var entityPath = fields["EntityPath"];
                log.LogInformation($"Using EventHub Namespace: {name} with Event Hub name: {entityPath}");
                return ($"{name}", entityPath);
            }

            string namespaceName = "";
            string hubName = "";

            try
            {
                var split = input.Split("|");
                hubName = split[1];
                if (split[0].ToLower().EndsWith("servicebus.windows.net"))
                {
                    namespaceName = split[0].Split('.')[0];
                }
                else
                {
                    namespaceName = split[0];
                }

                log.LogInformation($"Using EventHub Namespace: {namespaceName} with Event Hub name: {hubName}");
                return (namespaceName, hubName);
            }
            catch (Exception exe)
            {
                log.LogError($"Unable to parse EventHub info: {exe.Message}");
                return ("", "");
            }

        }

        /// <summary>
        /// Returns true for the Event Hubs development emulator connection formats.
        /// The emulator does not expose Azure Resource Manager, so consumer groups
        /// must not be created or removed through ARM.
        /// </summary>
        internal static bool IsEventHubEmulatorConnectionString(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return false;
            }

            var fields = input.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2))
                .Where(part => part.Length == 2)
                .ToDictionary(
                    part => part[0].Trim(),
                    part => part[1].Trim(),
                    StringComparer.OrdinalIgnoreCase);

            if (fields.TryGetValue("UseDevelopmentEmulator", out var emulatorFlag) &&
                bool.TryParse(emulatorFlag, out var useEmulator) &&
                useEmulator)
            {
                return true;
            }

            if (!fields.TryGetValue("Endpoint", out var endpoint))
            {
                return false;
            }

            endpoint = endpoint.TrimEnd('/');
            var host = endpoint.StartsWith("sb://", StringComparison.OrdinalIgnoreCase)
                ? endpoint.Substring("sb://".Length)
                : endpoint;
            host = host.Split('/')[0].Split(':')[0];
            return host.Equals("eventhubs-emulator", StringComparison.OrdinalIgnoreCase);
        }

        public (int, int, int, int) GetCommitErrorScannedAndWorkerCompleteCounts()
        {
            return (databaseCommitMessages, databaseErrorMessages, eventsScanned, workersCompleted);
        }

        private Task InitializeEventHandler(PartitionInitializingEventArgs args)
        {
            try
            {
                if (args.CancellationToken.IsCancellationRequested)
                {
                    return Task.CompletedTask;
                }

                log.LogDebug($"Initialize EventHub partition: {args.PartitionId} from EnqueueTime {utcMonitorStart}");

                // If no checkpoint was found, start processing events enqueued now -5 minutes or in the future.
                // This should be the case -- rely on timestamp, not a checkpoint to ensure nothing is missed across multiple instances
                EventPosition startPositionWhenNoCheckpoint = EventPosition.FromEnqueuedTime(utcMonitorStart);
                args.DefaultStartingPosition = startPositionWhenNoCheckpoint;
            }
            catch
            {
            }

            return Task.CompletedTask;
        }
        private Task ProcessErrorHandler(ProcessErrorEventArgs eventArgs)
        {
            try
            {
                // Write details about the error to the console window
                log.LogError($"\tPartition '{eventArgs.PartitionId}': an unhandled exception was encountered. This was not expected to happen.");
                log.LogError(eventArgs.Exception.Message);
            }
            catch (Exception exe)
            {
                log.LogError($"Failure to process event error args: {exe.Message}");
                HasEventMonitorClientError = true;
            }
            return Task.CompletedTask;
        }

        private Task ProcessEventHandler(ProcessEventArgs eventArgs)
        {
            return ProcessEventData(eventArgs.Data);
        }

        private Task ProcessEventData(EventData eventData)
        {
            string dbName;
            try
            {
                var msg = JsonSerializer.Deserialize<EventHubMessageFormat>(Encoding.UTF8.GetString(eventData.Body.ToArray()));
                if ((!string.IsNullOrWhiteSpace(msg!.Properties.LogMsg.JobName) && msg.Properties.LogMsg.JobName.ToLower() == jobName.ToLower()) || (this.jobName.ToLower() == "all"))
                {
                    IncrementEventsScanned(); //only count events that are relevant to this job
                    if (log.IsEnabled(LogLevel.Debug) || this.jobName.ToLower() == "all")
                    {
                        var json = JsonSerializer.Serialize(msg);
                        if (log.IsEnabled(LogLevel.Debug))
                        {
                            log.LogDebug("{EventJson}", json);
                        }
                        else
                        {
                            if (msg.Level.ToLower() == "error" ||  msg.Properties.LogMsg.LogType == LogType.ScriptError)
                            {
                                log.LogError("{EventJson}", json);
                            }
                            else
                            {
                                log.LogInformation("{EventJson}", json);
                            }
                        }
                    }
                    if (this.jobName.ToLower() != "all")
                    {
                        switch (msg.Properties.LogMsg.LogType)
                        {
                            case LogType.Commit:
                                if (StreamEvents && log.IsEnabled(LogLevel.Information))
                                    log.LogInformation("{LogType,-10}{Message,-31}{Server,-20}\t{Database}", msg.Properties.LogMsg.LogType.ToString(), msg.Properties.LogMsg.Message, msg.Properties.LogMsg.ServerName.ToString(), msg.Properties.LogMsg.DatabaseName);
                                dbName = $"{msg.Properties.LogMsg.ServerName.ToLower().Trim()}:{msg.Properties.LogMsg.DatabaseName.ToLower().Trim()}";
                                lock (eventStateLock)
                                {
                                    if (committedDbs.Add(dbName))
                                    {
                                        IncrementDatabaseCommitMessages();
                                    }
                                }
                                break;
                            case LogType.Error:
                                if (StreamEvents && log.IsEnabled(LogLevel.Error))
                                    log.LogError("{LogType,-10}{Message,-31}{Server,-20}\t{Database}", msg.Properties.LogMsg.LogType.ToString(), msg.Properties.LogMsg.Message, msg.Properties.LogMsg.ServerName.ToString(), msg.Properties.LogMsg.DatabaseName);
                                dbName = $"{msg.Properties.LogMsg.ServerName.ToLower().Trim()}:{msg.Properties.LogMsg.DatabaseName.ToLower().Trim()}";
                                lock (eventStateLock)
                                {
                                    if (errorDbs.Add(dbName))
                                    {
                                        IncrementDatabaseErrorsMessages();
                                    }
                                }
                                break;
                            case LogType.WorkerCompleted:
                                if (StreamEvents && log.IsEnabled(LogLevel.Information))
                                    log.LogInformation("{LogType,-25}{Message,-31}", msg.Properties.LogMsg.LogType.ToString(), msg.Properties.LogMsg.Message);
                                IncrementWorkerCompletedMessages();
                                break;
                            case LogType.ScriptLog:
                            case LogType.ScriptError:
                            default:
                                if (StreamEvents && log.IsEnabled(LogLevel.Debug))
                                    log.LogDebug("{EventJson}", JsonSerializer.Serialize(msg));
                                break;
                        }
                    }
                }
                else
                {
                    Interlocked.Increment(ref skippedEvents);
                } 
                    

            }
            catch (Exception exe)
            {
                log.LogError($"Failure to process event message: {exe.Message}");
            }
            return Task.CompletedTask;
        }

        public async Task MonitorEventHub(bool stream, DateTime? monitorUtcStart, CancellationToken cancellationToken)
        {
            try
            {
                if (!monitorUtcStart.HasValue)
                {
                    utcMonitorStart = DateTime.UtcNow.AddMinutes(-5);
                }
                else
                {
                    utcMonitorStart = monitorUtcStart.Value;
                }
                StreamEvents = stream;
                // Start the processing
                await EventClient.StartProcessingAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exe) when (ShouldUseRelayEventMonitor(
                exe,
                ccR.RelayProxyManager.Endpoint))
            {
                log.LogWarning("Direct Event Hub access is blocked. Monitoring through the Azure Relay proxy.");
                await StopEventProcessorAfterStartupFailureAsync().ConfigureAwait(false);
                await MonitorEventHubThroughRelayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exe) when (
                ShouldUseCheckpointFreeConsumer(storageAccountKey, ccR.RelayProxyManager.Endpoint) &&
                ccR.RelayProxyClient.IsFallbackEligible(exe))
            {
                log.LogWarning("Direct Blob checkpoint access failed. Monitoring Event Hub without persistent checkpoints from enqueue time.");
                await StopEventProcessorAfterStartupFailureAsync().ConfigureAwait(false);
                await MonitorEventHubWithoutCheckpointsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exe)
            {
                log.LogError($"Error starting Event Processor monitoring: {exe.ToString()}");
                HasEventMonitorClientError = true;
            }

        }

        internal static bool ShouldUseCheckpointFreeConsumer(string storageKey, string relayProxyEndpoint) =>
            string.IsNullOrWhiteSpace(storageKey) && !string.IsNullOrWhiteSpace(relayProxyEndpoint);

        private async Task MonitorEventHubWithoutCheckpointsAsync(CancellationToken cancellationToken)
        {
            try
            {
                (string namespaceName, string hubName) = GetEventHubNamespaceAndName(eventHubconnectionString);
                this.eventhubNamespace = namespaceName;
                this.eventHub = hubName;
                if (!consumerGroupInitialized)
                {
                    this.consumerGroup = IsEventHubEmulatorConnectionString(eventHubconnectionString)
                        ? EmulatorConsumerGroupName
                        : CreateCustomConsumerGroup(
                            eventHubSubscription,
                            eventHubResourceGroup,
                            namespaceName,
                            hubName,
                            this.jobName);
                    consumerGroupInitialized = true;
                }

                _eventConsumerClient = ConnectionStringValidator.IsEventHubConnectionString(eventHubconnectionString)
                    ? new EventHubConsumerClient(this.consumerGroup, eventHubconnectionString)
                    : new EventHubConsumerClient(
                        this.consumerGroup,
                        $"{namespaceName}.servicebus.windows.net",
                        hubName,
                        Aad.AadHelper.TokenCredential);

                var partitionIds = await _eventConsumerClient
                    .GetPartitionIdsAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var partitionTasks = new List<Task>(partitionIds.Length);
                foreach (var partitionId in partitionIds)
                {
                    partitionTasks.Add(ReadPartitionWithoutCheckpointsAsync(partitionId, monitorCancellation));
                }
                await Task.WhenAll(partitionTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exe) when (ShouldUseRelayEventMonitor(
                exe,
                ccR.RelayProxyManager.Endpoint))
            {
                log.LogWarning("Direct Event Hub access is blocked. Monitoring through the Azure Relay proxy.");
                if (_eventConsumerClient != null)
                {
                    await _eventConsumerClient.DisposeAsync().ConfigureAwait(false);
                    _eventConsumerClient = null!;
                }
                await MonitorEventHubThroughRelayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exe)
            {
                log.LogError($"Error monitoring Event Hub without Blob checkpoints: {exe}");
                HasEventMonitorClientError = true;
            }
        }

        internal static bool ShouldUseRelayEventMonitor(Exception exception, string relayProxyEndpoint) =>
            !string.IsNullOrWhiteSpace(relayProxyEndpoint) &&
            ccR.RelayProxyClient.GetExceptions(exception).Any(candidate =>
                candidate is UnauthorizedAccessException &&
                candidate.Message.Contains(
                    "Ip has been prevented to connect to the endpoint",
                    StringComparison.OrdinalIgnoreCase));

        private async Task MonitorEventHubThroughRelayAsync(CancellationToken cancellationToken)
        {
            try
            {
                _eventRelayClient = new ccR.RelayProxyClient(ccR.RelayProxyManager.Endpoint);
                var authenticationRecoveryAttempts = 0;
                while (!cancellationToken.IsCancellationRequested)
                {
                    IReadOnlyList<byte[]> eventBodies;
                    try
                    {
                        if (string.IsNullOrWhiteSpace(_eventRelaySessionId))
                        {
                            _eventRelaySessionId = await _eventRelayClient.StartEventMonitorAsync(
                                eventhubNamespace,
                                eventHub,
                                consumerGroup,
                                utcMonitorStart,
                                cancellationToken).ConfigureAwait(false);
                        }

                        eventBodies = await _eventRelayClient.PollEventMonitorAsync(
                            _eventRelaySessionId,
                            cancellationToken).ConfigureAwait(false);
                        authenticationRecoveryAttempts = 0;
                    }
                    catch (Exception exception) when (
                        !cancellationToken.IsCancellationRequested &&
                        ccR.RelayProxyClient.IsTransientAuthenticationFailure(exception))
                    {
                        authenticationRecoveryAttempts++;
                        if (authenticationRecoveryAttempts >= ccR.RelayProxyClient.MaxEventMonitorAuthenticationRecoveryAttempts)
                        {
                            throw;
                        }

                        log.LogWarning(
                            "Relay authentication temporarily failed while monitoring Event Hub. " +
                            "Retrying ({Attempt}/{Maximum})...",
                            authenticationRecoveryAttempts,
                            ccR.RelayProxyClient.MaxEventMonitorAuthenticationRecoveryAttempts);
                        await Task.Delay(
                            TimeSpan.FromSeconds(Math.Min(authenticationRecoveryAttempts * 5, 30)),
                            cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    foreach (var eventBody in eventBodies)
                    {
                        await ProcessEventData(new EventData(new BinaryData(eventBody))).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exe)
            {
                log.LogError($"Error monitoring Event Hub through Azure Relay: {exe}");
                HasEventMonitorClientError = true;
            }
            finally
            {
                await StopRelayMonitorSessionAsync().ConfigureAwait(false);
            }
        }

        private async Task StopRelayMonitorSessionAsync()
        {
            if (_eventRelayClient == null || string.IsNullOrWhiteSpace(_eventRelaySessionId))
            {
                return;
            }

            var client = _eventRelayClient;
            var sessionId = _eventRelaySessionId;
            _eventRelayClient = null!;
            _eventRelaySessionId = string.Empty;
            using var cleanupTimeout = new CancellationTokenSource(ExecutionOptions.CleanupTimeout);
            try
            {
                await client.StopEventMonitorAsync(sessionId, cleanupTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception exe)
            {
                log.LogDebug($"Event Hub Relay monitor cleanup returned: {exe.Message}");
            }
        }

        private async Task StopEventProcessorAfterStartupFailureAsync()
        {
            if (_eventClient == null)
            {
                return;
            }

            try
            {
                await _eventClient.StopProcessingAsync().ConfigureAwait(false);
            }
            catch (Exception exe)
            {
                log.LogDebug($"Event Processor cleanup after startup failure returned: {exe.Message}");
            }
            _eventClient.ProcessEventAsync -= ProcessEventHandler;
            _eventClient.ProcessErrorAsync -= ProcessErrorHandler;
            _eventClient = null!;
        }

        private async Task ReadPartitionWithoutCheckpointsAsync(
            string partitionId,
            CancellationTokenSource monitorCancellation)
        {
            try
            {
                log.LogDebug($"Initialize EventHub partition: {partitionId} from EnqueueTime {utcMonitorStart}");
                await foreach (var partitionEvent in _eventConsumerClient.ReadEventsFromPartitionAsync(
                    partitionId,
                    EventPosition.FromEnqueuedTime(utcMonitorStart),
                    monitorCancellation.Token))
                {
                    await ProcessEventData(partitionEvent.Data).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (monitorCancellation.IsCancellationRequested)
            {
            }
            catch
            {
                await monitorCancellation.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
        
        public string CreateCustomConsumerGroup(string subscriptionId, string resourceGroup, string namespaceName, string hubName, string jobName)
        {
            if (IsEventHubEmulatorConnectionString(eventHubconnectionString))
            {
                consumerGroupInitialized = true;
                return EmulatorConsumerGroupName;
            }

            if (!string.IsNullOrWhiteSpace(subscriptionId) && !string.IsNullOrWhiteSpace(resourceGroup))
            {
                try
                {
                    var groupName = $"sbm-{jobName}-{Guid.NewGuid().ToString().Substring(0, 4)}";
                    var ehResourceId = EventHubResource.CreateResourceIdentifier(subscriptionId, resourceGroup, namespaceName, hubName);
                    var eventHub = ArmHelper.SbmArmClient.GetEventHubResource(ehResourceId);
                    var consumerGroups = eventHub.GetEventHubsConsumerGroups();
                    var result = consumerGroups.CreateOrUpdate(Azure.WaitUntil.Completed,groupName, new EventHubsConsumerGroupData());

                    log.LogInformation($"Created custom Event Hub Consumer Group: {groupName}");
                    customConsumerGroupCreated = true;
                    return groupName;
                    
                }
                catch(Exception exe)
                {
                    log.LogError($"Unable to create custom consumer group, using Consumer Group: {EventHubConsumerClient.DefaultConsumerGroupName}. Error: {exe.Message}");
                }
            }
            log.LogInformation($"Event Hub Resource Group name and/or subscription ID were not provided. Using Consumer Group:{EventHubConsumerClient.DefaultConsumerGroupName}");
            return EventHubConsumerClient.DefaultConsumerGroupName;
   
        }

        public void RemoveCustomConsumerGroup()
        {
            if (IsEventHubEmulatorConnectionString(eventHubconnectionString))
            {
                log.LogInformation($"No Azure Event Hub consumer group cleanup is required for the emulator.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(this.eventHubSubscription) && !string.IsNullOrWhiteSpace(this.eventHubResourceGroup) && this.consumerGroup != EventHubConsumerClient.DefaultConsumerGroupName)
            {
                try
                {
                    var ehResourceId = EventHubResource.CreateResourceIdentifier(this.eventHubSubscription, this.eventHubResourceGroup, this.eventhubNamespace, this.eventHub);

                    var consumerGroup = EventHubsConsumerGroupResource.CreateResourceIdentifier(this.eventHubSubscription, this.eventHubResourceGroup, this.eventhubNamespace, this.eventHub, this.consumerGroup);
                   var consumerResource = ArmHelper.SbmArmClient.GetEventHubsConsumerGroupResource(consumerGroup);
                    consumerResource.Delete(Azure.WaitUntil.Completed);
                    log.LogInformation($"Removed custom Event Hub Consumer Group: {this.consumerGroup}");

                }
                catch (Exception)
                {
                    log.LogError($"Unable to remove custom consumer group {this.consumerGroup}");
                }
            }else
            {
                log.LogInformation($"No custom consumer group to remove.");
            }
        }

        public void Dispose()
        {
            // NOTE: Dispose() implements IDisposable, which is inherently synchronous by
            // contract; this class does not implement IAsyncDisposable. The blocking
            // .GetAwaiter().GetResult() calls below are therefore an architectural constraint
            // of the disposal pattern rather than an oversight. Impact is minimal since Dispose()
            // is invoked once per job execution, not per-database or in a hot loop.
            var hadEventClient = _eventClient != null || _eventConsumerClient != null || customConsumerGroupCreated;
            if (skippedEvents > 0)
            {
                log.LogDebug(
                    "Ignored {EventCount} unrelated Event Hub events after filtering for job '{JobName}'; no matching error events were discarded",
                    skippedEvents,
                    jobName);
            }
            if (_eventClient != null)
            {
                _eventClient.StopProcessing();
                _eventClient.ProcessEventAsync -= ProcessEventHandler;
                _eventClient.ProcessErrorAsync -= ProcessErrorHandler;
                _eventClient = null!;
            }
            if (_eventConsumerClient != null)
            {
                _eventConsumerClient.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _eventConsumerClient = null!;
            }
            if (_eventRelayClient != null && !string.IsNullOrWhiteSpace(_eventRelaySessionId))
            {
                StopRelayMonitorSessionAsync().GetAwaiter().GetResult();
            }
            if (hadEventClient)
            {
                RemoveCustomConsumerGroup();
            }
            if (_blobClient != null)
            {
                _blobClient = null!;
            }
        }
    }
}
