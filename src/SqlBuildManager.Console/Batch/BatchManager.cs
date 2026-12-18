using Azure.Core;
using Azure.ResourceManager;
using azB = Azure.ResourceManager.Batch;
using Azure.ResourceManager.Batch.Models;
using Azure.ResourceManager.Models;
using Azure.Storage;
using Azure.Storage.Blobs;
using Microsoft.Azure.Batch;
using Microsoft.Azure.Batch.Auth;
using Microsoft.Azure.Batch.Common;
using Microsoft.Extensions.Logging;
using SqlBuildManager.Console.Aad;
using SqlBuildManager.Console.CloudStorage;
using SqlBuildManager.Console.CommandLine;
using SqlBuildManager.Console.ContainerShared;
using SqlBuildManager.Console.Relay;
using SqlBuildManager.Console.Threaded;
using SqlBuildManager.Interfaces.Console;
using SqlBuildManager.Connection;
using SqlBuildManager.SqlBuild;
using SqlBuildManager.SqlBuild.MultiDb;
using SqlBuildManager.SqlBuild.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Azure.ResourceManager.Batch;

namespace SqlBuildManager.Console.Batch
{
    public class BatchManager
    {
        readonly bool isDebug;
        public enum BatchType
        {
            Run,
            Query
        }
        internal sealed record BatchContainerTaskDefinition(
            string CommandLine,
            IReadOnlyDictionary<string, string> EnvironmentVariables);
        private static ILogger log = SqlBuildManager.Logging.ApplicationLogging.CreateLogger(System.Reflection.MethodBase.GetCurrentMethod()!.DeclaringType!);
        private CommandLineArgs cmdLine;

        // Batch resource settings
        private string PoolName = ExecutionOptions.DefaultBatchPoolName;
        private const string JobIdFormat = ExecutionOptions.BatchJobIdFormat;

        private string queryFile = string.Empty;
        private string outputFile = string.Empty;
        private BatchType batchType = BatchType.Run;
        private const string baseTargetFormat = ExecutionOptions.BatchTargetFileFormat;
        public BatchManager(CommandLineArgs cmdLine)
        {
            this.cmdLine = cmdLine;

            if (!string.IsNullOrWhiteSpace(cmdLine.BatchArgs.BatchPoolName))
            {
                PoolName = cmdLine.BatchArgs.BatchPoolName;
            }

            isDebug = SqlBuildManager.Logging.ApplicationLogging.IsDebug();
        }
        public BatchManager(CommandLineArgs cmdLine, string queryFile, string outputFile) : this(cmdLine)
        {
            this.queryFile = queryFile;
            this.outputFile = outputFile;
            batchType = BatchType.Query;
        }

        /// <summary>
        /// Creates a BatchClient using either Managed Identity or shared key credentials.
        /// </summary>
        /// <param name="cmdLine">Command line arguments containing batch connection info</param>
        /// <returns>Configured BatchClient instance</returns>
        private static BatchClient GetBatchClient(CommandLineArgs cmdLine)
        {
            if (string.IsNullOrWhiteSpace(cmdLine.IdentityArgs.IdentityName))
            {
                if (string.IsNullOrWhiteSpace(cmdLine.ConnectionArgs.BatchAccountKey))
                {
                    throw new ArgumentException("--batchaccountkey is required when a Batch managed identity is not configured.", nameof(cmdLine));
                }

                log.LogDebug("Creating BatchClient with shared key credentials");
                var cred = new BatchSharedKeyCredentials(
                    cmdLine.ConnectionArgs.BatchAccountUrl,
                    cmdLine.ConnectionArgs.BatchAccountName,
                    cmdLine.ConnectionArgs.BatchAccountKey);
                return BatchClient.Open(cred);
            }

            log.LogInformation("Creating BatchClient with Managed Identity (token credentials)");
            static async Task<string> tokenProvider() => await AadHelper.GetBatchTokenString();
            var tokenCred = new BatchTokenCredentials(cmdLine.ConnectionArgs.BatchAccountUrl, tokenProvider);
            return BatchClient.Open(tokenCred);
        }

        public async Task<(int retval, string readOnlySas)> StartBatch(bool stream = false, bool unittest = false)
        {
            int cmdValid = ValidateBatchArgs(cmdLine, batchType);
            if (cmdValid != 0)
            {
                return (cmdValid, string.Empty);
            }


            //if extracting scripts from a platinum copy.. create the DACPAC here
            if (!string.IsNullOrWhiteSpace(cmdLine.DacPacArgs.PlatinumDbSource) && !string.IsNullOrWhiteSpace(cmdLine.DacPacArgs.PlatinumServerSource)) //using a platinum database as the source
            {
                log.LogInformation($"Extracting Platinum Dacpac from {cmdLine.DacPacArgs.PlatinumServerSource} : {cmdLine.DacPacArgs.PlatinumDbSource}");
                string dacpacName = Path.Combine(cmdLine.RootLoggingPath, cmdLine.DacPacArgs.PlatinumDbSource + ".dacpac");

                if (!DacPacHelper.ExtractDacPac(
                    cmdLine.DacPacArgs.PlatinumDbSource,
                    cmdLine.DacPacArgs.PlatinumServerSource,
                    cmdLine.AuthenticationArgs.AuthenticationType,
                    cmdLine.AuthenticationArgs.UserName,
                    cmdLine.AuthenticationArgs.Password,
                    dacpacName,
                    cmdLine.TimeoutRetryCount,
                    cmdLine.IdentityArgs.ClientId,
                    fallbackEligibility: RelayProxyManager.IsSqlFallbackEligible,
                    fallbackExtractor: RelayProxyManager.ExtractSqlTestDacpac))
                {
                    log.LogError($"Error creating the Platinum dacpac from {cmdLine.DacPacArgs.PlatinumServerSource} : {cmdLine.DacPacArgs.PlatinumDbSource}");
                }
                cmdLine.DacPacArgs.PlatinumDacpac = dacpacName;
            }

            //Check for the platinum dacpac and configure it if necessary
            log.LogInformation("Validating database overrides");
            int? myExitCode = 0;

            //TODO: fix this for queue!!!!
            //Validate the override settings (not needed if --servicebusconnection is provided
            int tmpVal = Validation.ValidateAndLoadMultiDbData(cmdLine.MultiDbRunConfigFileName, cmdLine, out MultiDbData multiData, out string[] errorMessages);
            if (tmpVal != 0)
            {
                log.LogError($"Unable to validate database config\r\n{string.Join("\r\n", errorMessages)}");
                return (tmpVal, string.Empty);
            }


            //Validate the platinum dacpac
            var tmpValReturn = Validation.ValidateAndLoadPlatinumDacpac(cmdLine, multiData);
            if (tmpValReturn.Item1 == (int)ExecutionReturn.DacpacDatabasesInSync)
            {
                return ((int)ExecutionReturn.DacpacDatabasesInSync, string.Empty);
            }
            else if (tmpValReturn.Item1 != 0)
            {
                return (tmpValReturn.Item1, string.Empty);
            }

            BatchClient batchClient = null!;

            //Get the batch and storage values
            string jobId, poolId, storageContainerName;
            (jobId, poolId, storageContainerName) = SetBatchJobAndStorageNames(cmdLine);
            log.LogInformation($"Using Azure Batch account: {cmdLine.ConnectionArgs.BatchAccountName} ({cmdLine.ConnectionArgs.BatchAccountUrl})");
            log.LogInformation($"Setting job id to: {jobId}");

            //Use the storage container name as the job name if using an override config (vs. queue)
            if (!string.IsNullOrWhiteSpace(cmdLine.MultiDbRunConfigFileName) && string.IsNullOrWhiteSpace(cmdLine.JobName))
            {
                cmdLine.JobName = storageContainerName;
            }

            string readOnlySasToken = string.Empty;
            try
            {

                log.LogInformation($"Batch job start: {DateTime.Now}");
                Stopwatch timer = new Stopwatch();
                timer.Start();

                //Get storage ready - use Managed Identity if no storage key provided
                BlobServiceClient storageSvcClient;
                StorageSharedKeyCredential storageCreds = null!;
                string outputContainerUrl;
                ComputeNodeIdentityReference storageIdentity = null!;

                if (!string.IsNullOrWhiteSpace(cmdLine.IdentityArgs.IdentityName))
                {
                    log.LogDebug($"Preparing Entra-authenticated container '{storageContainerName}'");
                    storageSvcClient = StorageManager.CreateStorageClient(cmdLine.ConnectionArgs.StorageAccountName, string.Empty);
                    outputContainerUrl = await StorageManager
                        .EnsureOutputContainerAsync(cmdLine.ConnectionArgs.StorageAccountName, storageContainerName)
                        .ConfigureAwait(false);
                    storageIdentity = new ComputeNodeIdentityReference
                    {
                        ResourceId = cmdLine.IdentityArgs.ResourceId
                    };
                }
                else
                {
                    storageSvcClient = StorageManager.CreateStorageClient(cmdLine.ConnectionArgs.StorageAccountName, cmdLine.ConnectionArgs.StorageAccountKey);
                    storageCreds = StorageManager.GetStorageSharedKeyCredential(cmdLine.ConnectionArgs.StorageAccountName, cmdLine.ConnectionArgs.StorageAccountKey);
                    outputContainerUrl = await StorageManager.GetOutputContainerSasUrlAsync(cmdLine.ConnectionArgs.StorageAccountName, cmdLine.ConnectionArgs.StorageAccountKey, storageContainerName, false).ConfigureAwait(false);
                }
                log.LogDebug($"Prepared output container for storage account '{cmdLine.ConnectionArgs.StorageAccountName}'");


                // Get a Batch client using account creds or Managed Identity
                batchClient = GetBatchClient(cmdLine);

                // Create a Batch pool, VM configuration, Windows Server image
                bool success = await CreateBatchPool(cmdLine, poolId);
                if (!success)
                {
                    log.LogError("Unable to create Batch node pool. Can not continue processing");
                    return ((int)ExecutionReturn.BatchPoolCreationError, "");
                }

                //  Make sure that the pool and nodes are stable and ready, otherwise return an error code
                var status = await PollBatchPoolAndNodeStatus(cmdLine, poolId, batchClient);
                if (status != 0)
                {
                    log.LogError("Batch pool failure.");
                    return (status, "");
                }

                // The collection of data files that are to be processed by the tasks
                List<string> inputFilePaths = new List<string>();
                if (!string.IsNullOrEmpty(cmdLine.DacPacArgs.PlatinumDacpac))
                {
                    inputFilePaths.Add(cmdLine.DacPacArgs.PlatinumDacpac);
                }
                if (!string.IsNullOrEmpty(cmdLine.DacPacArgs.TargetDacpac))
                {
                    inputFilePaths.Add(cmdLine.DacPacArgs.TargetDacpac);
                }
                if (!string.IsNullOrEmpty(cmdLine.BuildFileName))
                {
                    inputFilePaths.Add(cmdLine.BuildFileName);
                }
                if (!string.IsNullOrEmpty(cmdLine.MultiDbRunConfigFileName))
                {
                    inputFilePaths.Add(cmdLine.MultiDbRunConfigFileName);
                }
                if (!string.IsNullOrEmpty(queryFile))
                {
                    inputFilePaths.Add(queryFile);
                }


                //Get the list of DB targets and distribute across batch count
                var splitTargets = new List<string[]>();
                if (string.IsNullOrEmpty(cmdLine.ConnectionArgs.ServiceBusTopicConnectionString))
                {
                    int valRet = Validation.ValidateAndLoadMultiDbData(cmdLine.MultiDbRunConfigFileName, null!, out MultiDbData multiDb, out errorMessages);
                    List<IEnumerable<(string, List<DatabaseOverride>)>> concurrencyBuckets = null!;
                    if (valRet == 0)
                    {
                        if (cmdLine.ConcurrencyType == ConcurrencyType.Count)
                        {
                            //If it's just by count.. split evenly by the number of nodes
                            concurrencyBuckets = Concurrency.ConcurrencyByType(multiDb, cmdLine.BatchArgs.BatchNodeCount, cmdLine.ConcurrencyType);
                        }
                        else
                        {
                            //splitting by server is a little trickier, but run it and see what it does...
                            concurrencyBuckets = Concurrency.ConcurrencyByType(multiDb, cmdLine.Concurrency, cmdLine.ConcurrencyType);
                        }

                        //If we end up with fewer splits, then reduce the node count...
                        if (concurrencyBuckets.Count < cmdLine.BatchArgs.BatchNodeCount)
                        {
                            log.LogInformation($"NOTE! The number of targets ({concurrencyBuckets.Count}) is less than the requested node count ({cmdLine.BatchArgs.BatchNodeCount}). Changing the pool node count to {concurrencyBuckets.Count}");
                            cmdLine.BatchArgs.BatchNodeCount = concurrencyBuckets.Count;
                        }
                        else if (concurrencyBuckets.Count > cmdLine.BatchArgs.BatchNodeCount) //need to do some consolidating
                        {
                            log.LogInformation($"NOTE! When splitting by {cmdLine.ConcurrencyType.ToString()}, the number of targets ({concurrencyBuckets.Count}) is greater than the requested node count ({cmdLine.BatchArgs.BatchNodeCount}). Will consolidate to fit within the number of nodes");
                            concurrencyBuckets = Concurrency.RecombineServersToFixedBucketCount(multiDb, cmdLine.BatchArgs.BatchNodeCount);
                        }
                    }
                    else
                    {
                        throw new ArgumentException($"Error parsing database targets. {String.Join(Environment.NewLine, errorMessages)}");
                    }
                    splitTargets = Concurrency.ConvertBucketsToConfigLines(concurrencyBuckets);

                    //Write out each split file
                    string rootPath = Path.GetDirectoryName(cmdLine.MultiDbRunConfigFileName)!;
                    for (int i = 0; i < splitTargets.Count; i++)
                    {
                        var tmpName = Path.Combine(rootPath, string.Format(baseTargetFormat, i));
                        File.WriteAllLines(tmpName, splitTargets[i]);
                        inputFilePaths.Add(tmpName);
                    }
                }

                // Upload the data files to Azure Storage. This is the data that will be processed by each of the tasks that are
                // executed on the compute nodes within the pool.
                List<ResourceFile> inputFiles = new List<ResourceFile>();

                foreach (string filePath in inputFilePaths)
                {
                    inputFiles.Add(await StorageManager.UploadFileToBatchContainerAsync(
                        cmdLine.ConnectionArgs.StorageAccountName,
                        storageContainerName,
                        storageCreds,
                        filePath,
                        storageIdentity?.ResourceId ?? string.Empty).ConfigureAwait(false));
                }

                var taskDefinitions = CompileTaskDefinitions(
                    cmdLine,
                    inputFiles,
                    outputContainerUrl,
                    cmdLine.BatchArgs.BatchNodeCount,
                    cmdLine.BatchArgs.BatchPoolOs,
                    batchType,
                    unittest);
                foreach (var definition in taskDefinitions)
                {
                    log.LogDebug("Creating Batch container task with command: {CommandLine}", definition.CommandLine);
                }

                try
                {
                    // Create a Batch job
                    log.LogInformation($"Creating job [{jobId}]...");
                    CloudJob job = batchClient.JobOperations.CreateJob();
                    job.Id = jobId;
                    job.PoolInformation = new PoolInformation { PoolId = poolId };
                    job.Commit();
                }
                catch (BatchException be)
                {
                    // Accept the specific error code JobExists as that is expected if the job already exists
                    if (be.RequestInformation?.BatchError?.Code == BatchErrorCodeStrings.JobExists)
                    {
                        log.LogInformation($"The job {jobId} already existed when we tried to create it");
                    }
                    else
                    {
                        throw; // Any other exception is unexpected
                    }
                }

                // Create a collection to hold the tasks that we'll be adding to the job
                if (splitTargets.Count != 0)
                {
                    log.LogInformation($"Adding {splitTargets.Count} tasks to job [{jobId}]...");
                }
                else if (!string.IsNullOrWhiteSpace(cmdLine.ConnectionArgs.ServiceBusTopicConnectionString))
                {
                    log.LogInformation($"Adding tasks to job [{jobId}]...");
                }

                List<CloudTask> tasks = new List<CloudTask>();

                // Create each of the tasks to process on each node 
                for (int i = 0; i < taskDefinitions.Count; i++)
                {
                    string taskId = String.Format($"Task{i}");
                    var taskDefinition = taskDefinitions[i];

                    CloudTask task = new CloudTask(taskId, taskDefinition.CommandLine);
                    task.ResourceFiles = inputFiles;
                    task.EnvironmentSettings = taskDefinition.EnvironmentVariables
                        .Select(value => new EnvironmentSetting(value.Key, value.Value))
                        .ToList();
                    task.ContainerSettings = CreateTaskContainerSettings(cmdLine);
                    task.OutputFiles = new List<OutputFile>
                        {
                            new OutputFile(
                                filePattern: @"../std*.txt",
                                destination: new OutputFileDestination(CreateOutputDestination(outputContainerUrl, storageIdentity, taskId)),
                                uploadOptions: new OutputFileUploadOptions(uploadCondition: OutputFileUploadCondition.TaskCompletion)),
                             new OutputFile(
                                filePattern: @"../*.csv",
                                destination: new OutputFileDestination(CreateOutputDestination(outputContainerUrl, storageIdentity, taskId)),
                                uploadOptions: new OutputFileUploadOptions(uploadCondition: OutputFileUploadCondition.TaskCompletion)),
                             new OutputFile(
                                filePattern: @"../*.cfg",
                                destination: new OutputFileDestination(CreateOutputDestination(outputContainerUrl, storageIdentity, taskId)),
                                uploadOptions: new OutputFileUploadOptions(uploadCondition: OutputFileUploadCondition.TaskCompletion)),
                             new OutputFile(
                                filePattern: @"../*.log",
                                destination: new OutputFileDestination(CreateOutputDestination(outputContainerUrl, storageIdentity, taskId)),
                                uploadOptions: new OutputFileUploadOptions(uploadCondition: OutputFileUploadCondition.TaskCompletion))
                        };

                    tasks.Add(task);
                }

                // Add all tasks to the job.
                batchClient.JobOperations.AddTask(jobId, tasks);

                // Monitor task success/failure, specifying a maximum amount of time to wait for the tasks to complete.
                TimeSpan timeout = TimeSpan.FromMinutes(cmdLine.BatchArgs.JobMonitorTimeout);
                log.LogInformation($"Monitoring all tasks for 'Completed' state, timeout in {timeout}...");

                if (BatchProcessStartedEvent != null)
                {
                    BatchProcessStartedEvent(this, new BatchMonitorEventArgs(cmdLine, stream, unittest));
                }

                IEnumerable<CloudTask> addedTasks = batchClient.JobOperations.ListTasks(jobId);

                await batchClient.Utilities.CreateTaskStateMonitor().WhenAll(addedTasks, TaskState.Completed, timeout);

                if (BatchExecutionCompletedEvent != null)
                {
                    BatchExecutionCompletedEvent(this, new BatchMonitorEventArgs(cmdLine, stream, unittest));
                }

                log.LogInformation("All tasks reached a terminal state; validating exit results.");

                // Print task output
                log.LogInformation("Printing task output...");

                var completedtasks = batchClient.JobOperations.ListTasks(jobId).ToList();
                var succeededTaskCount = completedtasks.Count(task =>
                    task.ExecutionInformation.Result == TaskExecutionResult.Success ||
                    task.ExecutionInformation.ExitCode == 0);
                var failedTaskCount = completedtasks.Count - succeededTaskCount;
                log.LogInformation(
                    "Batch task results: {SucceededTaskCount} succeeded, {FailedTaskCount} failed.",
                    succeededTaskCount,
                    failedTaskCount);

                foreach (CloudTask task in completedtasks)
                {
                    string nodeId = task.ComputeNodeInformation?.ComputeNodeId ?? "<not assigned>";
                    log.LogInformation("---------------------------------");
                    log.LogInformation($"Task: {task.Id}");
                    log.LogInformation($"Node: {nodeId}");
                    log.LogInformation($"Exit Code: {task.ExecutionInformation.ExitCode}");
                    if (task.ExecutionInformation.FailureInformation != null)
                    {
                        var failure = task.ExecutionInformation.FailureInformation;
                        log.LogError(
                            "Batch task {TaskId} failed before returning an exit code. Code: {FailureCode}. Message: {FailureMessage}. Details: {FailureDetails}",
                            task.Id,
                            failure.Code,
                            failure.Message,
                            string.Join(", ", failure.Details.Select(detail => $"{detail.Name}={detail.Value}")));
                    }
                    if (isDebug || task.ExecutionInformation.ExitCode != 0 || task.ExecutionInformation.FailureInformation != null)
                    {
                        var standardOutput = ReadTaskOutput(task, "stdout.txt");
                        if (standardOutput != null && isDebug)
                        {
                            log.LogDebug("Standard output for task {TaskId}:{NewLine}{StandardOutput}",
                                task.Id,
                                Environment.NewLine,
                                standardOutput);
                        }
                        else if (standardOutput != null)
                        {
                            log.LogError("Standard output for failed task {TaskId}:{NewLine}{StandardOutput}",
                                task.Id,
                                Environment.NewLine,
                                standardOutput);
                        }
                    }
                    if (task.ExecutionInformation.ExitCode != 0)
                    {
                        var standardError = ReadTaskOutput(task, "stderr.txt");
                        if (standardError != null)
                        {
                            log.LogError("Standard error for task {TaskId}:{NewLine}{StandardError}",
                                task.Id,
                                Environment.NewLine,
                                standardError);
                        }
                        myExitCode = task.ExecutionInformation.ExitCode ?? (int)ExecutionReturn.BatchExecutionError;
                    }
                }
                log.LogInformation("---------------------------------");

                // Print out some timing info
                timer.Stop();
                log.LogInformation($"Batch job end: {DateTime.Now}");
                log.LogInformation($"Elapsed time: {timer.Elapsed}");



                //Finish the job out
                if (myExitCode == 0)
                {
                    log.LogInformation($"Setting job {jobId} status to Finished");
                    CloudJob j = batchClient.JobOperations.GetJob(jobId);
                    j.Terminate("Finished");
                }
                else
                {
                    log.LogInformation($"Setting job {jobId} status to exit code: {myExitCode}");
                    CloudJob j = batchClient.JobOperations.GetJob(jobId);
                    j.Terminate("Error");
                }


                log.LogInformation("Consolidating log files");
                await StorageManager.ConsolidateLogFiles(storageSvcClient, storageContainerName, inputFilePaths).ConfigureAwait(false);

                if (batchType == BatchType.Query)
                {
                    StorageManager.CombineQueryOutputfiles(storageSvcClient, storageContainerName, outputFile);
                }


                readOnlySasToken = string.IsNullOrWhiteSpace(cmdLine.ConnectionArgs.StorageAccountKey)
                    ? StorageManager.GetContainerRawUrl(cmdLine.ConnectionArgs.StorageAccountName, storageContainerName)
                    : await StorageManager.GetOutputContainerSasUrlAsync(cmdLine.ConnectionArgs.StorageAccountName, cmdLine.ConnectionArgs.StorageAccountKey, storageContainerName, true).ConfigureAwait(false);
                log.LogInformation($"The consolidated log files can be found in the Azure storage account '{cmdLine.ConnectionArgs.StorageAccountName}' in blob container '{storageContainerName}'");
                log.LogInformation("You can download \"Azure Storage Explorer\" from here: https://azure.microsoft.com/en-us/features/storage-explorer/");
                log.LogInformation("You can also get details on your Azure Batch execution from the \"Azure Batch Explorer\" found here: https://azure.github.io/BatchExplorer/");

            }
            catch (Exception exe)
            {
                log.LogError($"Exception when running batch job\r\n{exe.ToString()}");
                log.LogInformation($"Setting job {jobId} status to Failed");
                try
                {
                    CloudJob j = batchClient.JobOperations.GetJob(jobId);
                    j.Terminate("Failed");
                }
                catch { }
                myExitCode = (int)ExecutionReturn.BatchExecutionError;

            }
            finally
            {
                log.LogInformation("Batch complete");
                if (batchClient != null)
                {
                    if (cmdLine.BatchArgs.DeleteBatchJob)
                    {
                        try
                        {
                            log.LogInformation($"Requesting Batch Job deletion for Job ID: {jobId}");
                            batchClient.JobOperations.DeleteJob(jobId);
                        }
                        catch (Exception cleanupException)
                        {
                            log.LogError(cleanupException, $"Unable to delete Batch job {jobId}");
                        }
                    }

                    if (cmdLine.BatchArgs.DeleteBatchPool)
                    {
                        try
                        {
                            log.LogInformation($"Requesting Batch pool deletion for Pool ID: {poolId}");
                            int cleanupStatus = await CleanUpBatchNodes();
                            if (cleanupStatus != 0)
                            {
                                log.LogError($"Batch pool cleanup returned status {cleanupStatus}, but this will not replace the build result.");
                            }
                        }
                        catch (Exception cleanupException)
                        {
                            log.LogError(cleanupException, $"Unable to delete Batch pool {poolId}");
                        }
                    }

                    batchClient.Dispose();
                }
                SqlBuildManager.Logging.Threaded.Configure.CloseAndFlushAllLoggers();
            }

            if (myExitCode.HasValue)
            {

                log.LogInformation($"Exit Code: {myExitCode.Value}");
                return (myExitCode.Value, readOnlySasToken);
            }
            else
            {
                log.LogInformation($"Exit Code: {(int)ExecutionReturn.BatchJobMonitorTimeout}");
                return ((int)ExecutionReturn.BatchJobMonitorTimeout, readOnlySasToken);
            }

        }

        private string? ReadTaskOutput(CloudTask task, string fileName)
        {
            try
            {
                return task.GetNodeFile(fileName).ReadAsString();
            }
            catch (BatchException exception)
            {
                log.LogWarning(
                    exception,
                    "Unable to read {FileName} for Batch task {TaskId}; the task may have failed before a node file was created.",
                    fileName,
                    task.Id);
                return null;
            }
        }



        private int ValidateBatchArgs(CommandLineArgs cmdLine, BatchType batchType)
        {
            int tmpReturn;
            string[] errorMessages;
            if (batchType == BatchType.Run)
            {
                log.LogInformation("Validating general command parameters");

                tmpReturn = Validation.ValidateCommonCommandLineArgs(cmdLine, out errorMessages);
                if (tmpReturn != 0)
                {
                    foreach (var msg in errorMessages)
                    {
                        log.LogError(msg);
                    }
                    return tmpReturn;
                }
            }

            log.LogInformation("Validating batch command parameters");
            tmpReturn = Validation.ValidateBatchArguments(cmdLine, out errorMessages);
            if (tmpReturn != 0)
            {
                foreach (var msg in errorMessages)
                {
                    log.LogError(msg);
                }
                return tmpReturn;
            }

            return 0;
        }

        private (string jobId, string poolId, string storageContainerName) SetBatchJobAndStorageNames(CommandLineArgs cmdLine)
        {
            string jobId, poolId, storageContainerName;
            string jobToken = DateTime.Now.ToString("yyyy-MM-dd-HHmm-ss-fff");
            if (!string.IsNullOrWhiteSpace(cmdLine.BatchArgs.BatchJobName))
            {
                if (cmdLine.BatchArgs.BatchJobName.Length < 3 || cmdLine.BatchArgs.BatchJobName.Length > 41 || !Regex.IsMatch(cmdLine.BatchArgs.BatchJobName, @"^[a-z0-9]+(-[a-z0-9]+)*$"))
                {
                    throw new ArgumentException("The batch job name must be  lower case, between 3 and 41 characters in length, and the only special character allowed are dashes '-'");
                }

                jobId = cmdLine.BatchArgs.BatchJobName;
                poolId = PoolName;
                storageContainerName = cmdLine.BatchArgs.BatchJobName; // + "-" + jobToken; ;
            }
            else
            {
                jobId = string.Format(JobIdFormat, cmdLine.BatchArgs.BatchPoolOs, jobToken);
                poolId = PoolName;
                storageContainerName = jobToken;
            }

            return (jobId, poolId, storageContainerName);
        }



        public async Task<bool> CreateBatchPool(CommandLineArgs cmdLine, string poolId)
        {

            var batchAccountName = cmdLine.ConnectionArgs.BatchAccountName;
            var batchAccountKey = cmdLine.ConnectionArgs.BatchAccountKey.EncodeBase64();
            var batchUrl = cmdLine.ConnectionArgs.BatchAccountUrl;

            var nodeCount = cmdLine.BatchArgs.BatchNodeCount;
            var vmSize = cmdLine.BatchArgs.BatchVmSize;
            var os = cmdLine.BatchArgs.BatchPoolOs;

            var userAssignedResourceId = cmdLine.IdentityArgs.ResourceId;
            var userAssignedPrinId = cmdLine.IdentityArgs.PrincipalId;
            var userAssignedClientId = cmdLine.IdentityArgs.ClientId;
            string resourceGroupName;
            if (!string.IsNullOrWhiteSpace(cmdLine.BatchArgs.ResourceGroup))
            {
                resourceGroupName = cmdLine.BatchArgs.ResourceGroup;
            }
            else if (!string.IsNullOrWhiteSpace(cmdLine.IdentityArgs.ResourceGroup))
            {
                resourceGroupName = cmdLine.IdentityArgs.ResourceGroup;
            }
            else
            {
                throw new ArgumentException("Resource group must be specified either in for the Batch account or the Identity");
            }
            var subscriptionId = cmdLine.IdentityArgs.SubscriptionId;
            if (cmdLine.IdentityArgs != null) AadHelper.ManagedIdentityClientId = cmdLine.IdentityArgs.ClientId;
            if (cmdLine.IdentityArgs != null) AadHelper.TenantId = cmdLine.IdentityArgs.TenantId;


            log.LogInformation($"Creating pool [{poolId}]...");


            // get your azure access token, for more details of how Azure SDK get your access token, please refer to https://learn.microsoft.com/en-us/dotnet/azure/sdk/authentication?tabs=command-line
            ArmClient client = new ArmClient(AadHelper.TokenCredential);

            ResourceIdentifier batchAccountResourceId = azB.BatchAccountResource.CreateResourceIdentifier(subscriptionId, resourceGroupName, batchAccountName);
            azB.BatchAccountResource batchAccount = client.GetBatchAccountResource(batchAccountResourceId);

            // get the collection of this BatchAccountPoolResource
            azB.BatchAccountPoolCollection collection = batchAccount.GetBatchAccountPools();

            // invoke the operation

            azB.BatchAccountPoolData data = new azB.BatchAccountPoolData();

            data.Identity = new ManagedServiceIdentity("UserAssigned");
            data.Identity!.UserAssignedIdentities![new ResourceIdentifier(cmdLine.IdentityArgs!.ResourceId)] = new Azure.ResourceManager.Models.UserAssignedIdentity();

            if (os != OsType.Linux)
            {
                throw new ArgumentException("Azure Batch container execution supports Linux pools only.");
            }

            var containerImage = GetBatchContainerImage(cmdLine);
            var registryServer = NormalizeRegistryServer(cmdLine.ContainerRegistryArgs.RegistryServer);
            var containerRegistry = new BatchVmContainerRegistry()
            {
                RegistryServer = registryServer,
                IdentityResourceId = new ResourceIdentifier(userAssignedResourceId)
            };
            var containerConfiguration = new BatchVmContainerConfiguration("dockerCompatible");
            containerConfiguration.ContainerImageNames.Add(containerImage);
            containerConfiguration.ContainerRegistries.Add(containerRegistry);

            var imageReference = new BatchImageReference()
            {
                Publisher = "almalinux",
                Offer = "almalinux-hpc",
                Sku = "8_10-hpc-gen2",
                Version = "latest"
            };
            var virtualMachineConfiguration = new BatchVmConfiguration(
                imageReference: imageReference,
                nodeAgentSkuId: "batch.node.el 8")
            {
                ContainerConfiguration = containerConfiguration
            };
            data.DeploymentConfiguration = new BatchDeploymentConfiguration() { VmConfiguration = virtualMachineConfiguration };
            data.ScaleSettings = new BatchAccountPoolScaleSettings() { FixedScale = new BatchAccountFixedScaleSettings() { TargetDedicatedNodes = nodeCount } };
            data.VmSize = vmSize;

            if (!string.IsNullOrWhiteSpace(cmdLine.NetworkArgs.SubnetName) && !string.IsNullOrWhiteSpace(cmdLine.NetworkArgs.VnetName))
            {
                var vnetRg = string.IsNullOrWhiteSpace(cmdLine.NetworkArgs.ResourceGroup) ? resourceGroupName : cmdLine.NetworkArgs.ResourceGroup;
                var networkConfig = new BatchNetworkConfiguration()
                {
                    SubnetId = new ResourceIdentifier($"/subscriptions/{subscriptionId}/resourceGroups/{vnetRg}/providers/Microsoft.Network/virtualNetworks/{cmdLine.NetworkArgs.VnetName}/subnets/{cmdLine.NetworkArgs.SubnetName}")
                };
                data.NetworkConfiguration = networkConfig;
            }


            try
            {

                ArmOperation<BatchAccountPoolResource> lro = await collection.CreateOrUpdateAsync(Azure.WaitUntil.Completed, poolId, data);
                BatchAccountPoolResource result = lro.Value;
                BatchAccountPoolData resourceData = result.Data;
                log.LogInformation($"Successfully created {os} pool {poolId} with {nodeCount} nodes");

            }
            catch (Azure.RequestFailedException rfe)
            {
                if (rfe.ErrorCode == "PropertyCannotBeUpdated")
                {
                    try
                    {

                        log.LogInformation($"The pool {poolId} already existed when we tried to create it");
                        var poolresult = await collection.GetAsync(poolId);
                        var currentNodeCount = poolresult.Value.Data.ScaleSettings.FixedScale.TargetDedicatedNodes;
                        log.LogInformation($"Pre-existing node count {currentNodeCount}");
                        
                        bool poolNeedsUpdate = false;
                        
                        // Check if node count needs to be updated
                        if (currentNodeCount != nodeCount)
                        {
                            log.LogWarning($"The pool {poolId} node count of {currentNodeCount} does not match the requested node count of {nodeCount}");
                            if (currentNodeCount < nodeCount)
                            {
                                log.LogWarning($"Requested node count is greater then existing node count. Resizing pool to {nodeCount}");
                                var scaleSettings = new BatchAccountPoolScaleSettings() { FixedScale = new BatchAccountFixedScaleSettings() { TargetDedicatedNodes = nodeCount } };
                                poolresult.Value.Data.ScaleSettings = scaleSettings;
                                poolNeedsUpdate = true;
                            }
                            else
                            {
                                log.LogWarning("Existing node count is larger than requested node count. No pool node count changes being made");
                            }
                        }
                        
                        // Check if network configuration matches (subnet is immutable — requires pool recreation)
                        var existingSubnetId = poolresult.Value.Data.NetworkConfiguration?.SubnetId?.ToString();
                        var requestedSubnetId = data.NetworkConfiguration?.SubnetId?.ToString();
                        bool networkMismatch = !string.Equals(existingSubnetId ?? "", requestedSubnetId ?? "", StringComparison.OrdinalIgnoreCase);

                        var existingContainerConfiguration = poolresult.Value.Data.DeploymentConfiguration?.VmConfiguration?.ContainerConfiguration;
                        bool containerConfigurationMismatch =
                            existingContainerConfiguration == null ||
                            !existingContainerConfiguration.ContainerImageNames.Contains(containerImage, StringComparer.OrdinalIgnoreCase) ||
                            !existingContainerConfiguration.ContainerRegistries.Any(registry =>
                                string.Equals(registry.RegistryServer, registryServer, StringComparison.OrdinalIgnoreCase) &&
                                registry.IdentityResourceId == new ResourceIdentifier(userAssignedResourceId));

                        var existingVmConfiguration = poolresult.Value.Data.DeploymentConfiguration?.VmConfiguration;
                        var existingImageReference = existingVmConfiguration?.ImageReference;
                        bool vmConfigurationMismatch =
                            existingImageReference == null ||
                            !string.Equals(existingImageReference.Publisher, imageReference.Publisher, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(existingImageReference.Offer, imageReference.Offer, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(existingImageReference.Sku, imageReference.Sku, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(existingVmConfiguration?.NodeAgentSkuId, virtualMachineConfiguration.NodeAgentSkuId, StringComparison.OrdinalIgnoreCase);

                        if (networkMismatch || containerConfigurationMismatch || vmConfigurationMismatch)
                        {
                            if (networkMismatch)
                            {
                                log.LogWarning($"The pool {poolId} network configuration does not match. Existing subnet: '{existingSubnetId ?? "none"}', Requested subnet: '{requestedSubnetId ?? "none"}'");
                            }
                            if (containerConfigurationMismatch)
                            {
                                log.LogWarning($"The pool {poolId} does not have the requested container image and managed-identity registry configuration.");
                            }
                            if (vmConfigurationMismatch)
                            {
                                log.LogWarning($"The pool {poolId} does not use the requested Batch VM image and node agent.");
                            }
                            log.LogWarning($"Deleting pool {poolId} to recreate with immutable pool configuration...");
                            await poolresult.Value.DeleteAsync(Azure.WaitUntil.Completed);
                            log.LogInformation($"Pool {poolId} deleted. Recreating with the requested configuration...");

                            ArmOperation<BatchAccountPoolResource> lro = await collection.CreateOrUpdateAsync(Azure.WaitUntil.Completed, poolId, data);
                            BatchAccountPoolResource result = lro.Value;
                            log.LogInformation($"Successfully recreated {os} pool {poolId} with {nodeCount} nodes");
                            return true;
                        }

                        // Check if User-Assigned Managed Identity needs to be assigned
                        var requestedIdentityResourceId = new ResourceIdentifier(cmdLine.IdentityArgs.ResourceId);
                        bool identityAssigned = poolresult.Value.Data.Identity?.UserAssignedIdentities?.ContainsKey(requestedIdentityResourceId) == true;
                        if (!identityAssigned)
                        {
                            log.LogWarning($"The pool {poolId} does not have the required User-Assigned Managed Identity. Assigning identity: {cmdLine.IdentityArgs.ResourceId}");
                            poolresult.Value.Data.Identity = new ManagedServiceIdentity("UserAssigned")
                            {
                                UserAssignedIdentities = { [requestedIdentityResourceId] = new Azure.ResourceManager.Models.UserAssignedIdentity() }
                            };
                            poolNeedsUpdate = true;
                        }
                        else
                        {
                            log.LogInformation($"The pool {poolId} already has the required User-Assigned Managed Identity assigned");
                        }
                        
                        if (poolNeedsUpdate)
                        {
                            ArmOperation<BatchAccountPoolResource> lro = await collection.CreateOrUpdateAsync(Azure.WaitUntil.Completed, poolId, poolresult.Value.Data);
                            BatchAccountPoolResource result = lro.Value;
                            BatchAccountPoolData resourceData = result.Data;
                            log.LogInformation($"Successfully updated {os} pool {poolId}");
                        }
                    }
                    catch (Exception exe)
                    {
                        log.LogWarning($"Unable to get information on existing pool. {exe.ToString()}");
                        return false;
                    }
                }
                else
                {
                    log.LogError(rfe, $"The pool {poolId} failed to create. Unexpected error");
                    return false;
                }
            }
            catch (Exception exe)
            {
                log.LogError(exe, $"The pool {poolId} failed to create. Unexpected error");
                return false;
            }
            return true;

        }

        private static OutputFileBlobContainerDestination CreateOutputDestination(
            string containerUrl,
            ComputeNodeIdentityReference? identity,
            string path) =>
            identity == null
                ? new OutputFileBlobContainerDestination(containerUrl, path)
                : new OutputFileBlobContainerDestination(containerUrl, identity, path);



        /// <summary>
        /// Builds the fixed worker command and environment settings for each Batch task.
        /// </summary>
        /// <param name="args"></param>
        /// <param name="cmdLine"></param>
        /// <param name="poolNodeCount"></param>
        /// <returns></returns>
        internal IList<BatchContainerTaskDefinition> CompileTaskDefinitions(
            CommandLineArgs cmdLine,
            List<ResourceFile> inputFiles,
            string outputContainerUrl,
            int poolNodeCount,
            OsType os,
            BatchType bType,
            bool unitTest)
        {
            if (os != OsType.Linux)
            {
                throw new ArgumentException("Azure Batch container execution supports Linux pools only.", nameof(os));
            }

            // var z = inputFiles.Where(x => x.FilePath.ToLower().Contains(cmdLine.PackageName.ToLower())).FirstOrDefault();

            var taskDefinitions = new List<BatchContainerTaskDefinition>();
            for (int i = 0; i < poolNodeCount; i++)
            {
                var threadCmdLine = (CommandLineArgs)cmdLine.Clone();

                //Set package name to the path on the node (if set)
                if (!string.IsNullOrWhiteSpace(threadCmdLine.BuildFileName))
                {
                    var pkg = inputFiles.Where(x => x.FilePath.ToLower().Contains(Path.GetFileName(cmdLine.BuildFileName.ToLower()))).FirstOrDefault();
                    threadCmdLine.BuildFileName = pkg!.FilePath;
                }

                //Set the Platinum DacPac name to the path on the node (if set)
                if (!string.IsNullOrWhiteSpace(threadCmdLine.DacPacArgs.PlatinumDacpac))
                {
                    var dac = inputFiles.Where(x => x.FilePath.ToLower().Contains(Path.GetFileName(cmdLine.DacPacArgs.PlatinumDacpac.ToLower()))).FirstOrDefault();
                    threadCmdLine.DacPacArgs.PlatinumDacpac = dac!.FilePath;
                }

                //Set the target DacPac name to the path on the node (if set)
                if (!string.IsNullOrWhiteSpace(threadCmdLine.DacPacArgs.TargetDacpac))
                {
                    var tdac = inputFiles.Where(x => x.FilePath.ToLower().Contains(Path.GetFileName(cmdLine.DacPacArgs.TargetDacpac.ToLower()))).FirstOrDefault();
                    threadCmdLine.DacPacArgs.TargetDacpac = tdac!.FilePath;
                }

                //Set the queryfile name to the path on the node (if set)
                if (threadCmdLine.QueryFile != null && !string.IsNullOrWhiteSpace(threadCmdLine.QueryFile.Name))
                {
                    var qu = inputFiles.Where(x => x.FilePath.ToLower().Contains(Path.GetFileName(threadCmdLine.QueryFile.Name.ToLower()))).FirstOrDefault();
                    threadCmdLine.QueryFile = new FileInfo(qu!.FilePath);
                }

                //Set the name of the output file (if set)
                if (threadCmdLine.OutputFile != null)
                {
                    threadCmdLine.OutputFile = new FileInfo($"{threadCmdLine.OutputFile.Name}{i}.csv");
                }


                //Set the override file for this node.
                var tmp = string.Format(baseTargetFormat, i);
                var target = inputFiles.Where(x => x.FilePath.ToLower().Contains(tmp.ToLower())).FirstOrDefault();
                if (target != null)
                {
                    threadCmdLine.MultiDbRunConfigFileName = target.FilePath;
                }
                else if (!string.IsNullOrWhiteSpace(threadCmdLine.ConnectionArgs.ServiceBusTopicConnectionString))
                {
                    threadCmdLine.MultiDbRunConfigFileName = string.Empty;
                }

                threadCmdLine.BatchArgs.OutputContainerSasUrl = outputContainerUrl;

                var commandLine = $"--loglevel {threadCmdLine.LogLevel} batch worker";
                if (bType == BatchType.Query)
                {
                    commandLine += " query";
                }

                taskDefinitions.Add(new BatchContainerTaskDefinition(
                    commandLine,
                    EnvironmentVariableHelper.CreateRuntimeEnvironmentVariables(threadCmdLine, unitTest)));
            }

            return taskDefinitions;
        }

        internal static string GetBatchContainerImage(CommandLineArgs cmdLine)
        {
            var registryServer = NormalizeRegistryServer(cmdLine.ContainerRegistryArgs.RegistryServer);
            return $"{registryServer}/{cmdLine.ContainerRegistryArgs.ImageName}:{cmdLine.ContainerRegistryArgs.ImageTag}";
        }

        internal static TaskContainerSettings CreateTaskContainerSettings(CommandLineArgs cmdLine) =>
            new TaskContainerSettings(
                imageName: GetBatchContainerImage(cmdLine),
                workingDirectory: ContainerWorkingDirectory.TaskWorkingDirectory);

        private static string NormalizeRegistryServer(string registryServer)
        {
            return registryServer
                .Trim()
                .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
                .TrimEnd('/');
        }

        /// <summary>
        /// Gets a string array for all of the target DB override settings
        /// </summary>
        /// <param name="multiDBFileName"></param>
        /// <returns></returns>
        private static string[] GetTargetConfigValues(string multiDBFileName)
        {
            _ = Validation.ValidateAndLoadMultiDbData(multiDBFileName, null!, out MultiDbData multiDb, out string[] errorMessages);
            string cfg = MultiDbHelper.ConvertMultiDbDataToTextConfig(multiDb);
            return cfg.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>
        /// Divde up the override targets amongst the nodes
        /// </summary>
        /// <param name="unifiedSettings"></param>
        /// <param name="batchNodeCount"></param>
        /// <returns></returns>
        internal IList<string[]> SplitLoadEvenly(string[] allTargetConfig, int batchNodeCount)
        {
            IEnumerable<string> allDbTargets = allTargetConfig.AsEnumerable();
            IEnumerable<IEnumerable<string>> dividedDbTargets = allDbTargets.SplitIntoChunks(batchNodeCount);
            List<string[]> splitLoad = new List<string[]>();
            if (dividedDbTargets.Count() <= batchNodeCount)
            {
                foreach (IEnumerable<string> targetList in dividedDbTargets)
                {
                    splitLoad.Add(targetList.ToArray());
                }
            }
            else
            {
                log.LogError(String.Format("Divided targets and execution server count do not match: {0} and {1} respectively", dividedDbTargets.Count().ToString(), batchNodeCount));
            }

            return splitLoad;
        }


        public async Task<int> PreStageBatchNodes()
        {
            log.LogInformation("Validating batch pre-stage command parameters");
            int tmpReturn = Validation.ValidateBatchPreStageArguments(ref cmdLine, out string[] errorMessages);
            if (tmpReturn != 0)
            {
                foreach (var msg in errorMessages)
                {
                    log.LogError(msg);
                }
                return tmpReturn;
            }

            log.LogInformation("Creating Batch pool nodes ");

            // Get a Batch client using account creds or Managed Identity
            using var batchClient = GetBatchClient(cmdLine);

            // Create a Batch pool, VM configuration, Windows Server image
            // bool success = CreateBatchPoolLegacy(batchClient, poolId, cmdLine.BatchArgs.BatchNodeCount, cmdLine.BatchArgs.BatchVmSize, cmdLine.BatchArgs.BatchPoolOs);
            bool success = await CreateBatchPool(cmdLine, PoolName);
            if (!success)
            {
                log.LogError("Unable to create Batch node pool. Cannot continue processing");
                return (int)ExecutionReturn.BatchPoolCreationError;
            }
            var status = await PollBatchPoolAndNodeStatus(cmdLine, PoolName, batchClient);
            if (status == 0)
            {
                log.LogInformation($"Batch pool of {cmdLine.BatchArgs.BatchNodeCount} nodes created for account {cmdLine.ConnectionArgs.BatchAccountName} ");
                return 0;
            }
            else
            {
                log.LogError("There was a problem creating the Batch pool/nodes. Please see prior log messages");
                return (int)ExecutionReturn.BatchNodeUnavailable;
            }

        }

        private async Task<int> PollBatchPoolAndNodeStatus(CommandLineArgs cmdLine, string poolName, BatchClient batchClient)
        {
            log.LogInformation($"Waiting for pool {poolName} to be created");
            var nodeCount = cmdLine.BatchArgs.BatchNodeCount;
            if (!cmdLine.BatchArgs.PollBatchPoolStatus) log.LogInformation($"--pollbatchpoolstatus flag set to 'false'. Pool is being created, but you will not get regular updates on the status. If you want to attach to pool to get status, you rerun the same command with '--pollbatchpoolstatus true' at any time.");


            while (true)
            {
                var status = batchClient.PoolOperations.GetPool(PoolName, null, null);
                if (status.AllocationState != AllocationState.Steady)
                {
                    if (cmdLine.BatchArgs.PollBatchPoolStatus) log.LogInformation($"Pool status: {status.AllocationState}");
                    await Task.Delay(ExecutionOptions.ResourceProvisioningPollingInterval);
                }
                else
                {
                    break;
                }
            }

            log.LogInformation("Waiting for all nodes to complete creation");
            while (true)
            {
                var status = batchClient.PoolOperations.GetPool(PoolName, null, null);
                var nodes = status.ListComputeNodes(null, null);


                if (nodes.Where(n => n.State == ComputeNodeState.Unusable).Any())
                {
                    var badCount = nodes.Where(n => n.State == ComputeNodeState.Unusable).Count();
                    var badStatuses = nodes.Where(n => n.State == ComputeNodeState.Unusable).Select(n => n.State.ToString());
                    log.LogError($"There was a problem creating {badCount} compute nodes. Please check to see if you have exceeded your core quota and request a quota increase if necessary");
                    log.LogError($"Statuses of failed nodes: {string.Join(", ", badStatuses)}");
                    return (int)ExecutionReturn.BatchNodeUnavailable;
                }


                if (nodes.Where(n => n.State != ComputeNodeState.Idle).Any())
                {
                    if (isDebug)
                    {
                        await nodes.ForEachAsync(n =>
                        {
                            log.LogDebug($"Node '{n.Id}' state = '{n.State}'");
                        });
                    }
                    else if (cmdLine.BatchArgs.PollBatchPoolStatus)
                    {
                        var grp = nodes.GroupBy(n => n.State);
                        grp.ToList().ForEach(g =>
                        {
                            var cnt = g.First().State;
                            log.LogInformation($"State: {g.Count().ToString().PadLeft(2, '0')} nodes at {g.First().State}");
                        });
                    }

                    await Task.Delay(ExecutionOptions.BatchNodePollingInterval);
                }

                else
                {

                    if (cmdLine.BatchArgs.PollBatchPoolStatus)
                    {
                        nodes.ToList().ForEach(n =>
                        {
                            log.LogInformation($"Node '{n.Id}' state = '{n.State}'");
                        });
                    }
                    if (nodes.Where(n => n.State == ComputeNodeState.Idle).Count() != nodeCount)
                    {
                        var badCount = nodeCount - nodes.Where(n => n.State == ComputeNodeState.Idle).Count();
                        var badStatuses = nodes.Where(n => n.State == ComputeNodeState.Idle).Select(n => n.State.ToString());
                        log.LogError($"There was a problem creating {badCount} compute nodes. Please check to see if you have exceeded your core quota and request a quota increase if necessary");
                        log.LogError($"Statuses of failed nodes: {string.Join(", ", badStatuses)}");
                        return (int)ExecutionReturn.BatchNodeUnavailable;
                    }
                    else
                    {
                        log.LogInformation("All nodes ready for work!");
                        break;
                    }

                }
            }
            return 0;

        }

        public async Task<int> CleanUpBatchNodes()
        {
            log.LogInformation("Validating batch cleanup command parameters");
            int tmpReturn = Validation.ValidateBatchCleanUpArguments(ref cmdLine, out string[] errorMessages);
            if (tmpReturn != 0)
            {
                foreach (var msg in errorMessages)
                {
                    log.LogError(msg);
                }
                return tmpReturn;
            }

            log.LogInformation("Cleaning up (deleting) Batch pool nodes ");
            if (!cmdLine.BatchArgs.PollBatchPoolStatus) log.LogInformation($"--pollbatchpoolstatus flag set to 'false'. Pool is being deleted, but you will not get regular updates on the status. If you want to attach to pool to get status, you rerun the same command with '--pollbatchpoolstatus true' at any time.");
            bool isPolling = false;
            try
            {
                // Get a Batch client using account creds or Managed Identity
                var batchClient = GetBatchClient(cmdLine);


                log.LogInformation($"Deleting batch pool {PoolName} from Batch account {cmdLine.ConnectionArgs.BatchAccountName}");

                //Delete the pool
                batchClient.PoolOperations.DeletePool(PoolName);

                var pool = batchClient.PoolOperations.GetPool(PoolName, null, null);
                var count = batchClient.PoolOperations.ListComputeNodes(PoolName, null, null).Count();
                while (pool != null && pool.State == PoolState.Deleting && count > 0)
                {
                    isPolling = true;
                    count = batchClient.PoolOperations.ListComputeNodes(PoolName, null, null).Count();
                    if (cmdLine.BatchArgs.PollBatchPoolStatus) log.LogInformation($"Pool delete in progress. Current node count: {count}");
                    await Task.Delay(ExecutionOptions.BatchNodePollingInterval);

                }
                log.LogInformation($"Pool {PoolName} successfully deleted");
                return 0;
            }
            catch (Exception exe)
            {
                if (exe.Message.ToLower().IndexOf("notfound") > -1)
                {
                    if (isPolling)
                    {
                        log.LogInformation($"Pool {PoolName} successfully deleted");
                    }
                    else
                    {
                        log.LogInformation($"The {PoolName} pool was not found. Was it already deleted?");
                    }
                    return 0;
                }
                else
                {
                    log.LogError($"Error encountered trying to delete pool {PoolName} from Batch account {cmdLine.ConnectionArgs.BatchAccountName}.{Environment.NewLine}{exe.ToString()}");
                    return (int)ExecutionReturn.BatchCleanupError;
                }
            }
        }

        public event BatchMonitorEventHandler? BatchProcessStartedEvent;
        public event BatchMonitorEventHandler? BatchExecutionCompletedEvent;

    }



}