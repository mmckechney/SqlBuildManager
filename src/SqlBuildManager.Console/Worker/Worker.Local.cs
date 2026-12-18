using Microsoft.Extensions.Logging;
using SqlBuildManager.Console.Aad;
using SqlBuildManager.Console.CloudStorage;
using SqlBuildManager.Console.CommandLine;
using SqlBuildManager.Console.KeyVault;
using SqlBuildManager.Console.Threaded;
using SqlBuildManager.Interfaces.Console;
using SqlBuildManager.Connection;
using SqlBuildManager.SqlBuild.MultiDb;
using SqlBuildManager.SqlBuild.Models;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using SqlBuildManager.SqlBuild;
using sqlB = SqlBuildManager.SqlBuild;
using sqlM = SqlBuildManager.SqlBuild.Models;
using Cryptography = SqlBuildManager.Console.CommandLine.Cryptography;
using System.Threading.Tasks;

namespace SqlBuildManager.Console
{
    internal partial class Worker
    {
        internal static async Task<int> RunLocalBuildAsync(CommandLineArgs cmdLine)
        {
            SqlBuildManager.Logging.ApplicationLogging.SetLogLevel(cmdLine.LogLevel);
            log = SqlBuildManager.Logging.ApplicationLogging.CreateLogger<Worker>(Program.applicationLogFileName, cmdLine.RootLoggingPath);


            bool decryptSuccess;
            string workingDir = "";
            DateTime start = DateTime.Now;
            (decryptSuccess, cmdLine) = Cryptography.DecryptSensitiveFields(cmdLine);
            if (!decryptSuccess)
            {
                log.LogWarning("There was an error decrypting one or more value from the --settingsfile. Please check that you are using the correct --settingsfilekey value");
                return (int)ExecutionReturn.RunInitializationError;
            }

            try
            {
                cmdLine.BuildFileName = Path.GetFullPath(cmdLine.BuildFileName);
                log.LogDebug("Entering Local Build Execution");
                log.LogInformation($"Running Local Build with: {cmdLine.BuildFileName}");


                //We need an override setting. if not provided, we need to glean it from the SqlSyncBuildProject.xml file 
                List<DatabaseOverride> overrides = new List<DatabaseOverride>();
                MultiDbData multiDbData = null!;
                if (!string.IsNullOrWhiteSpace(cmdLine.MultiDbRunConfigFileName) && !string.IsNullOrWhiteSpace(cmdLine.BuildFileName))
                {
                    var x = Validation.ValidateAndLoadMultiDbData(cmdLine.MultiDbRunConfigFileName, cmdLine, out MultiDbData multiData, out string[] errorMessages);
                    if (string.IsNullOrWhiteSpace(cmdLine.Server))
                    {
                        cmdLine.Server = multiData.First().ServerName;
                        overrides = multiData.First().Overrides;
                    }
                    if (string.IsNullOrWhiteSpace(cmdLine.Database))
                    {
                        cmdLine.Database = overrides.First().OverrideDbTarget;
                    }

                    if (multiData.Count > 1)
                    {
                        multiDbData = multiData;
                    }

                }
                else if (string.IsNullOrWhiteSpace(cmdLine.ManualOverRideSets) && !string.IsNullOrWhiteSpace(cmdLine.BuildFileName))
                {
                    cmdLine.ManualOverRideSets = await sqlB.SqlBuildFileHelper.InferOverridesFromPackageAsync(cmdLine.BuildFileName, cmdLine.Database).ConfigureAwait(false);
                    overrides = new List<DatabaseOverride>() { ParseSingleDatabaseOverride(cmdLine.Server, cmdLine.ManualOverRideSets) };
                }
                else if (!string.IsNullOrWhiteSpace(cmdLine.ManualOverRideSets))
                {
                    overrides = new List<DatabaseOverride>() { ParseSingleDatabaseOverride(cmdLine.Server, cmdLine.ManualOverRideSets) };
                }


                if (string.IsNullOrEmpty(cmdLine.RootLoggingPath))
                {
                    cmdLine.RootLoggingPath = Directory.GetCurrentDirectory();
                }

                var extractResult = await sqlB.SqlBuildFileHelper.ExtractSqlBuildZipFileAsync(cmdLine.BuildFileName, workingDirectory: workingDir, resetWorkingDirectory: true, overwriteExistingProjectFiles: true).ConfigureAwait(false);
                if (!extractResult.success)
                {
                    log.LogError($"Unable to extract build file: {cmdLine.BuildFileName}. {extractResult.result}");
                    return -1;
                }
                workingDir = extractResult.workingDirectory;
                string projFilePath = extractResult.projectFilePath;
                string projectFileName = extractResult.projectFileName;

                var (success, buildModel) = await sqlB.SqlBuildFileHelper.LoadSqlBuildProjectFileAsync(projectFileName, validateSchema: true).ConfigureAwait(false);
                if (!success)
                {
                    log.LogError($"Unable to load and extract build file: {cmdLine.BuildFileName}");
                    return -1;
                }

                sqlM.SqlBuildRunData sqlBuildRunData = new sqlM.SqlBuildRunData()
                {
                    ForceCustomDacpac = false,
                    BuildDataModel = buildModel,
                    IsTransactional = cmdLine.Transactional,
                    BuildDescription = cmdLine.Description,
                    BuildRevision = cmdLine.BuildRevision,
                    LogToDatabaseName = cmdLine.LogToDatabaseName,
                    TargetDatabaseOverrides = overrides,
                    ProjectFileName = projectFileName,
                    BuildFileName = cmdLine.BuildFileName,
                    AllowObjectDelete = cmdLine.AllowObjectDelete,


                };
                ConnectionData connData = new ConnectionData()
                {
                    SQLServerName = cmdLine.Server,
                    DatabaseName = cmdLine.Database,
                    AuthenticationType = cmdLine.AuthenticationArgs.AuthenticationType,
                    UserId = cmdLine.AuthenticationArgs.UserName,
                    Password = cmdLine.AuthenticationArgs.Password,
                    ManagedIdentityClientId = cmdLine.IdentityArgs.ClientId,
                    DatabasePlatform = cmdLine.AuthenticationArgs.DatabasePlatform,
                    TrustServerCertificate = cmdLine.AuthenticationArgs.TrustServerCertificate
                };
                // For PostgreSQL/MySQL Entra auth, use identity name as UserId (database principal name)
                if ((connData.DatabasePlatform == DatabasePlatform.PostgreSQL || connData.DatabasePlatform == DatabasePlatform.MySQL)
                    && string.IsNullOrEmpty(connData.UserId)
                    && !string.IsNullOrEmpty(cmdLine.IdentityArgs.IdentityName))
                {
                    connData.UserId = cmdLine.IdentityArgs.IdentityName;
                }
                sqlB.SqlBuildHelper helper = new sqlB.SqlBuildHelper(connData, true, "", cmdLine.Transactional);
                LocalRunInfo.Sq1SyncBuildData = buildModel;
                LocalRunInfo.BuildZipFileName = cmdLine.BuildFileName;
                LocalRunInfo.WorkingDirectory = workingDir;

                if (multiDbData == null)
                {
                    var runDataModel = new SqlBuildManager.SqlBuild.Models.SqlBuildRunDataModel(
                        buildDataModel: sqlBuildRunData.BuildDataModel ?? buildModel,
                        buildType: sqlBuildRunData.BuildType,
                        server: sqlBuildRunData.Server,
                        buildDescription: sqlBuildRunData.BuildDescription,
                        startIndex: sqlBuildRunData.StartIndex,
                        projectFileName: sqlBuildRunData.ProjectFileName,
                        isTrial: sqlBuildRunData.IsTrial,
                        runItemIndexes: sqlBuildRunData.RunItemIndexes,
                        runScriptOnly: sqlBuildRunData.RunScriptOnly,
                        buildFileName: sqlBuildRunData.BuildFileName,
                        logToDatabaseName: sqlBuildRunData.LogToDatabaseName,
                        isTransactional: sqlBuildRunData.IsTransactional,
                        platinumDacPacFileName: sqlBuildRunData.PlatinumDacPacFileName,
                        targetDatabaseOverrides: sqlBuildRunData.TargetDatabaseOverrides,
                        forceCustomDacpac: sqlBuildRunData.ForceCustomDacpac,
                        buildRevision: sqlBuildRunData.BuildRevision,
                        defaultScriptTimeout: sqlBuildRunData.DefaultScriptTimeout,
                        allowObjectDelete: sqlBuildRunData.AllowObjectDelete);

                    await helper.ProcessBuildAsync(runData: runDataModel, allowableTimeoutRetries: cmdLine.TimeoutRetryCount);
                }
                else
                {
                    multiDbData.ProjectFileName = projectFileName;
                    multiDbData.RunAsTrial = cmdLine.Trial;
                    multiDbData.BuildFileName = cmdLine.BuildFileName;
                    multiDbData.BuildDescription = cmdLine.Description;
                    multiDbData.BuildData = buildModel;
                    var res = await helper.ProcessMultiDbBuildAsync(multiDbData, projectFileName);
                    log.LogInformation(res.ToString());
                }
            }
            finally
            {
                await sqlB.SqlBuildFileHelper.CleanUpAndDeleteWorkingDirectoryAsync(workingDir).ConfigureAwait(false);
            }
            TimeSpan span = DateTime.Now - start;
            string msg = "Total Run time: " + span.ToString();
            log.LogInformation(msg);
            log.LogDebug("Exiting Single Build Execution");

            if (LocalRunInfo.Success)
                return 0;
            else
                return -2;
        }

        internal static DatabaseOverride ParseSingleDatabaseOverride(string serverName, string overrideValue)
        {
            if (string.IsNullOrWhiteSpace(overrideValue))
            {
                throw new ArgumentException("A database override must be provided in the format 'default,target'.", nameof(overrideValue));
            }

            var overrideSet = overrideValue.Trim();
            var firstComma = overrideSet.IndexOf(',');
            var serverSeparator = firstComma > 0 ? overrideSet.LastIndexOf(':', firstComma) : -1;
            if (serverSeparator >= 0)
            {
                overrideSet = overrideSet.Substring(serverSeparator + 1);
            }

            if (overrideSet.Contains(';'))
            {
                throw new ArgumentException("Local build execution accepts a single database override in the format 'default,target'. Use a multi-db override file for multiple targets.", nameof(overrideValue));
            }

            var values = overrideSet.Split(',', 2, StringSplitOptions.TrimEntries);
            if (values.Length != 2 || string.IsNullOrWhiteSpace(values[0]) || string.IsNullOrWhiteSpace(values[1]))
            {
                throw new ArgumentException("A database override must be provided in the format 'default,target'.", nameof(overrideValue));
            }

            var targetParts = values[1].Split('#', 2, StringSplitOptions.TrimEntries);
            return new DatabaseOverride
            {
                Server = serverName,
                DefaultDbTarget = values[0],
                OverrideDbTarget = targetParts[0],
                ConcurrencyTag = targetParts.Length == 2 ? targetParts[1] : string.Empty
            };
        }

        // NOTE: This is a System.ComponentModel.BackgroundWorker.ProgressChanged event handler,
        // whose delegate signature (void(object, ProgressChangedEventArgs)) is fixed and
        // synchronous by the legacy BackgroundWorker API. `await` cannot be used here without
        // replacing BackgroundWorker with a Task/async-based mechanism, so blocking calls below
        // (e.g. .GetAwaiter().GetResult()) are an architectural constraint, not an oversight.
        private static void Bg_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {

            if (e.UserState is sqlB.GeneralStatusEventArgs) //Update the general run status
            {
                var stat = (sqlB.GeneralStatusEventArgs)e.UserState;
                log.LogInformation(stat.StatusMessage);
                if (stat.StatusMessage.ToLower().Contains("build failure") || stat.StatusMessage.ToLower().Contains("build failed"))
                {
                    LocalRunInfo.Success = false;
                }
            }

            else if (e.UserState is sqlB.CommitFailureEventArgs)
            {
                log.LogError("Failed to Commit Build " + ((sqlB.CommitFailureEventArgs)e.UserState).ErrorMessage);
                LocalRunInfo.Success = false;
            }
            else if (e.UserState is sqlB.ScriptRunStatusEventArgs)
            {
                log.LogInformation(((sqlB.ScriptRunStatusEventArgs)e.UserState).Status);
            }
            else if (e.UserState is sqlB.ScriptRunProjectFileSavedEventArgs)
            {
                log.LogInformation("Saving updated build file to disk");
                try
                {
                    sqlB.SqlBuildFileHelper.PackageProjectFileIntoZipAsync(LocalRunInfo.Sq1SyncBuildData, LocalRunInfo.WorkingDirectory, LocalRunInfo.BuildZipFileName, includeHistoryAndLogs: true).GetAwaiter().GetResult();
                    log.LogInformation("Build file saved to disk");
                }
                catch (Exception exe)
                {
                    log.LogError(exe.ToString());
                }
            }
            else if (e.UserState is Exception)
            {
                log.LogError("ERROR!" + ((Exception)e.UserState).Message);
            }
        }

        internal static Task<int> RunThreadedExecutionAsync(CommandLineArgs cmdLine, bool unittest)
        {
            return RunThreadedExecutionAsync(cmdLine, unittest, null!);
        }

        internal static async Task<int> RunThreadedExecutionAsync(CommandLineArgs cmdLine, bool unittest, BuildExecutionContext context)
        {
            SqlBuildManager.Logging.ApplicationLogging.SetLogLevel(cmdLine.LogLevel);
            if (string.IsNullOrWhiteSpace(cmdLine.RootLoggingPath))
            {
                cmdLine.RootLoggingPath = Directory.GetCurrentDirectory();
            }
            log = SqlBuildManager.Logging.ApplicationLogging.CreateLogger<Worker>(Program.applicationLogFileName, cmdLine.RootLoggingPath);

            (var success, cmdLine) = Init(cmdLine);
            if(!success)
            {
                log.LogError("There was a problem initilizing command settings");
                return (int)ExecutionReturn.RunInitializationError;
            }
    
            if (cmdLine.IdentityArgs != null)
            {
                AadHelper.ManagedIdentityClientId = cmdLine.IdentityArgs.ClientId;
                AadHelper.TenantId = cmdLine.IdentityArgs.TenantId;
            }
            DateTime start = DateTime.Now;
            log.LogDebug("Entering Threaded Execution");
            log.LogDebug(cmdLine.ToStringExtension(StringType.Basic));
            log.LogDebug(cmdLine.ToStringExtension(StringType.Batch));
            log.LogInformation("Running Threaded Execution...");
            ThreadedManager tManager = new ThreadedManager(cmdLine, null!, context);
            int retVal = await tManager.ExecuteAsync();
            ExecutionReturn exeResult;
            if (Enum.TryParse<ExecutionReturn>(retVal.ToString(), out exeResult))
            {
                switch (exeResult)
                {
                    case ExecutionReturn.Successful:
                        log.LogInformation("Completed Successfully");
                        break;
                    case ExecutionReturn.DacpacDatabasesInSync:
                        log.LogInformation("Datbases already in sync");
                        retVal = (int)ExecutionReturn.Successful;
                        break;
                    default:
                        log.LogWarning($"Completed with Errors - check log [{exeResult.ToString()}]");
                        break;
                }

            }
            else
            {
                log.LogWarning($"Completed with Errors - check log. Return code [{retVal.ToString()}]");
            }

            TimeSpan span = DateTime.Now - start;
            string msg = "Total Run time: " + span.ToString();
            log.LogInformation(msg);

            if (!String.IsNullOrEmpty(cmdLine.BatchArgs.OutputContainerSasUrl) ||
                (!string.IsNullOrWhiteSpace(cmdLine.ConnectionArgs.StorageAccountName) &&
                 !string.IsNullOrWhiteSpace(cmdLine.JobName)))
            {
                log.LogInformation("Writing log files to storage...");
                await StorageManager.WriteLogsToBlobContainer(cmdLine.ConnectionArgs.StorageAccountName, cmdLine.ConnectionArgs.StorageAccountKey, cmdLine.JobName, cmdLine.RootLoggingPath);
            }

            log.LogDebug("Exiting Threaded Execution");
            return retVal;

        }

        private static class LocalRunInfo
        {
            public static sqlM.SqlSyncBuildDataModel Sq1SyncBuildData { get; set; } = null!;
            public static string WorkingDirectory { get; set; } = string.Empty;
            public static string BuildZipFileName { get; set; } = string.Empty;
            public static bool Success { get; set; } = true;
        }
    }
}
