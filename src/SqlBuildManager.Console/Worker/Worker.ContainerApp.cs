using Microsoft.Extensions.Logging;
using SqlBuildManager.Console.Aad;
using SqlBuildManager.Console.CommandLine;
using SqlBuildManager.Console.ContainerApp;
using SqlBuildManager.Console.ContainerShared;
using SqlBuildManager.Console.KeyVault;
using System;
using System.IO;
using System.Threading.Tasks;

namespace SqlBuildManager.Console
{
    internal partial class Worker
    {
        internal static int SaveAndEncryptContainerAppSettings(CommandLineArgs cmdLine, bool clearText)
        {
            cmdLine.BatchArgs = null!;
            cmdLine.NetworkArgs = null!;
            cmdLine.AciArgs = null!;
            cmdLine.KubernetesArgs = null!;
            cmdLine.ConnectionArgs.BatchAccountKey = null!;
            cmdLine.ConnectionArgs.BatchAccountName = null!;
            cmdLine.ConnectionArgs.BatchAccountUrl = null!;
            cmdLine.IdentityArgs.PrincipalId = null!;
            cmdLine.IdentityArgs.ResourceId = null!;
            
            return SaveAndEncryptSettings(cmdLine, clearText);
        }
        internal static async Task<int> ContainerAppsRun(CommandLineArgs cmdLine, bool unittest, bool stream, bool monitor, bool deleteWhenDone, bool force)
        {
            (var x, cmdLine) = Init(cmdLine);
            FileInfo? packageFileInfo = string.IsNullOrWhiteSpace(cmdLine.BuildFileName) ? null : new FileInfo(cmdLine.BuildFileName);
            FileInfo? dacpacFileInfo = string.IsNullOrWhiteSpace(cmdLine.DacpacName) ? null : new FileInfo(cmdLine.DacpacName);
            var res = await GenericContainer.PrepAndUploadContainerBuildPackage(cmdLine, packageFileInfo!, dacpacFileInfo!, force);
            if (res != 0)
            {
                log.LogError("Failed to upload build package to Blob storage");
                return 1;
            }

            res = await EnqueueOverrideTargets(cmdLine);
            if (res != 0)
            {
                log.LogError("Failed to enqueue override targets");
                return 1;
            }

            res = await ContainerAppDeploy(cmdLine, unittest, stream, true, deleteWhenDone);
            if (res != 0)
            {
                log.LogError("Container App operation failed with exit code {ExitCode}; see the deployment or worker execution error above.", res);
                log.LogInformation("Cleaning up any remaining queue messages...");
                await DeQueueOverrideTargets(cmdLine);
                return res;
            }
            else
            {
                return res;
            }
        }
        internal static async Task<int> ContainerAppDeploy(CommandLineArgs cmdLine, bool unittest, bool stream, bool monitor, bool deleteWhenDone)
        {
            bool initSuccess;
            (initSuccess, cmdLine) = Init(cmdLine);
            var validationErrors = Validation.ValidateContainerAppArgs(cmdLine);

            if (validationErrors.Count > 0)
            {
                validationErrors.ForEach(m => log.LogError(m));
                return -1;
            }
            int retVal = 0;
            var utcMonitorStart = DateTime.UtcNow;
            var logLevel = Logging.ApplicationLogging.GetLogLevelString();
            var success = await ContainerApp.ContainerAppManager.DeployContainerApp(cmdLine, logLevel);
            if (!success)
            {
                log.LogError("Container App resource deployment failed.");
                retVal = -7;
            }


            if (success && monitor)
            {
                retVal = await MonitorContainerAppRuntimeProgress(cmdLine, stream, utcMonitorStart, unittest);
                if (retVal != 0)
                    log.LogError("Container App deployed, but monitored worker execution failed with exit code {ExitCode}.", retVal);
            }
            if (deleteWhenDone)
            {
                success = await ContainerAppManager.DeleteContainerApp(cmdLine);
                if (!success)
                {
                    log.LogError("Container App cleanup failed.");
                    if (retVal == 0) retVal = -6;
                }
            }

            return retVal;

        }

      

        internal static async Task<int> ContainerAppTestSettings(CommandLineArgs cmdLine)
        {
            bool initSuccess;
            (initSuccess, cmdLine) = Init(cmdLine);
            var validationErrors = Validation.ValidateContainerAppArgs(cmdLine);

            if (validationErrors.Count > 0)
            {
                validationErrors.ForEach(m => log.LogError(m));
            }
            ContainerAppManager.SetEnvVariablesForTest(cmdLine);
            return await ContainerAppWorker_RunBuild(cmdLine);
        }

        internal static async Task<int> MonitorContainerAppRuntimeProgress(CommandLineArgs cmdLine, bool stream, DateTime? utcMonitorStart, bool unitest)
        {

            if (string.IsNullOrWhiteSpace(cmdLine.JobName))
            {
                log.LogError("A --jobname value is required.");
                return 1;
            }

            var retVal = await MonitorServiceBusRuntimeProgress(cmdLine, stream, utcMonitorStart, unitest, false);
            await ConsolidateRuntimeLogFiles(cmdLine).ConfigureAwait(false);

            return retVal;
        }

        #region Container Worker Methods

        internal static async Task<int> ContainerAppWorker_RunBuild(CommandLineArgs cmdLine)
        {
            bool initSuccess;
            (initSuccess, cmdLine) = Init(cmdLine);
            cmdLine.RunningAsContainer = true;
            cmdLine = ContainerShared.EnvironmentVariableHelper.ReadRuntimeEnvironmentVariables(cmdLine);
            (bool discard, cmdLine) = KeyVaultHelper.GetSecrets(cmdLine);
            cmdLine = ContainerShared.EnvironmentVariableHelper.ReadRuntimeEnvironmentVariables(cmdLine);
            if (cmdLine.IdentityArgs != null)
            {
                AadHelper.ManagedIdentityClientId = cmdLine.IdentityArgs.ClientId;
                AadHelper.TenantId = cmdLine.IdentityArgs.TenantId;
            }
            cmdLine.ContainerAppArgs.RunningAsContainerApp = true;

            SqlBuildManager.Logging.ApplicationLogging.SetLogLevel(cmdLine.LogLevel);
            cmdLine.RootLoggingPath = Path.Combine(Directory.GetCurrentDirectory(), "logs");
            if (!Directory.Exists(cmdLine.RootLoggingPath))
            {
                Directory.CreateDirectory(cmdLine.RootLoggingPath);
            }
            return await GenericContainer.GenericContainerWorker_RunQueueBuild(cmdLine);
        }
        #endregion
    }
}
