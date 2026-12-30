using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace FWEledit
{
    public sealed class ElementsSessionService
    {
        public bool SaveCurrentSession(ElementsSaveContext context)
        {
            if (context == null)
            {
                return false;
            }

            bool progressStarted = false;
            bool completed = false;
            try
            {
                if (context.ListCollection == null)
                {
                    return true;
                }

                NavigationSnapshot navSnapshot = context.CaptureNavigationSnapshot != null ? context.CaptureNavigationSnapshot() : null;
                if (context.BeginProgress != null)
                {
                    context.BeginProgress();
                    progressStarted = true;
                }
                if (context.SetProgress != null)
                {
                    context.SetProgress(5);
                }

                string elementsPath = context.ElementsPath ?? string.Empty;
                if (string.IsNullOrWhiteSpace(elementsPath) || !File.Exists(elementsPath))
                {
                    if (context.PromptSavePath == null)
                    {
                        return false;
                    }
                    elementsPath = context.PromptSavePath();
                    if (string.IsNullOrWhiteSpace(elementsPath))
                    {
                        return false;
                    }
                    context.ElementsPath = elementsPath;
                }

                if (context.ValidateUniqueIds != null && !context.ValidateUniqueIds())
                {
                    return false;
                }
                if (!ConfirmVersionConfigMatch(context.ListCollection))
                {
                    return false;
                }
                if (!ConfirmValidatorWarnings(context.ListCollection, context.LogError))
                {
                    return false;
                }
                if (context.FlushPendingDescriptions != null && !context.FlushPendingDescriptions())
                {
                    return false;
                }
                if (context.ConversationList != null
                    && context.ListCollection.ConversationListIndex > -1
                    && context.ListCollection.Lists.Length > context.ListCollection.ConversationListIndex)
                {
                    context.ListCollection.Lists[context.ListCollection.ConversationListIndex].elementValues[0][0] =
                        context.ConversationList.GetBytes();
                }

                if (context.SetProgress != null)
                {
                    context.SetProgress(25);
                }
                if (!SaveElementsFileSafely(context.ListCollection, context.ElementsPath, context.AssetManager, context.LogError))
                {
                    if (context.ErrorMessageHandler != null)
                    {
                        context.ErrorMessageHandler("SAVING ERROR!\nFailed to write elements.data safely.");
                    }
                    return false;
                }

                if (context.AssetManager != null)
                {
                    if (context.SetProgress != null)
                    {
                        context.SetProgress(70);
                    }
                    string syncSummary;
                    if (!context.AssetManager.ApplyWorkspaceChangesToGame(out syncSummary))
                    {
                        if (context.ShowInfoMessage != null)
                        {
                            context.ShowInfoMessage("Saved elements.data, but resource sync failed:\n" + syncSummary);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(syncSummary)
                        && !syncSummary.StartsWith("No PCK", StringComparison.OrdinalIgnoreCase))
                    {
                        if (context.SyncSummaryHandler != null)
                        {
                            context.SyncSummaryHandler(syncSummary);
                        }
                    }
                }

                if (context.ClearDirtyTracking != null)
                {
                    context.ClearDirtyTracking();
                }
                if (context.SetProgress != null)
                {
                    context.SetProgress(100);
                }
                if (context.EndProgress != null)
                {
                    context.EndProgress();
                    progressStarted = false;
                }
                if (context.RestoreNavigationSnapshot != null)
                {
                    context.RestoreNavigationSnapshot(navSnapshot);
                }
                completed = true;
                return true;
            }
            catch (Exception ex)
            {
                if (context.LogError != null)
                {
                    context.LogError("SaveCurrentSession", ex);
                }
                if (context.ErrorMessageHandler != null)
                {
                    context.ErrorMessageHandler("SAVING ERROR!\nThis error mostly occurs of configuration and elements.data mismatch");
                }
                return false;
            }
            finally
            {
                if (!completed && progressStarted && context.EndProgress != null)
                {
                    context.EndProgress();
                }
            }
        }

        private bool SaveElementsFileSafely(eListCollection listCollection, string targetPath, AssetManager assetManager, Action<string, Exception> logError)
        {
            string tempPath = string.Empty;
            try
            {
                string dir = Path.GetDirectoryName(targetPath);
                if (string.IsNullOrWhiteSpace(dir))
                {
                    return false;
                }
                Directory.CreateDirectory(dir);

                tempPath = AssetManager.GetTemporaryFilePath(targetPath, "elements", ".tmp_fweledit");
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }

                listCollection.Save(tempPath);
                if (!VerifyTempElementsFile(listCollection, tempPath, logError))
                {
                    return false;
                }

                if (File.Exists(targetPath))
                {
                    string backupDir = AssetManager.GetBackupDirectory("elements");
                    AssetManager.CreateTimestampedZipBackup(targetPath, backupDir, "elements");
                    AssetManager.CopyLatestBackup(targetPath, "elements");
                }

                ReplaceFileAtomically(tempPath, targetPath);
                return true;
            }
            catch (Exception ex)
            {
                if (logError != null)
                {
                    logError("SaveElementsFileSafely(" + targetPath + ")", ex);
                }
                try
                {
                    if (!string.IsNullOrWhiteSpace(tempPath) && File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                { }
                return false;
            }
        }
  
        private static bool VerifyTempElementsFile(eListCollection listCollection, string tempPath, Action<string, Exception> logError)
        {
            try
            {
                if (!File.Exists(tempPath) || new FileInfo(tempPath).Length <= 4)
                {
                    return false;
                }
                using (FileStream fs = File.OpenRead(tempPath))
                using (BinaryReader br = new BinaryReader(fs))
                {
                    short version = br.ReadInt16();
                    short signature = br.ReadInt16();
                    if (version != listCollection.Version || signature != listCollection.Signature)
                    {
                        if (logError != null)
                        {
                            logError("VerifyTempElementsFile header mismatch version "
                                + version + "/" + listCollection.Version
                                + " signature " + signature + "/" + listCollection.Signature, null);
                        }
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                if (logError != null)
                {
                    logError("VerifyTempElementsFile(" + tempPath + ")", ex);
                }
                return false;
            }
        }

        private static void ReplaceFileAtomically(string tempPath, string targetPath)
        {
            if (File.Exists(targetPath))
            {
                try
                {
                    File.Replace(tempPath, targetPath, null);
                    return;
                }
                catch
                {
                    // Fall through to copy; timestamped backup already made.
                }
                File.Copy(tempPath, targetPath, true);
                File.Delete(tempPath);
            }
            else
            {
                File.Move(tempPath, targetPath);
            }
        }

        private static bool ConfirmVersionConfigMatch(eListCollection listCollection)
        {
            if (listCollection == null || string.IsNullOrWhiteSpace(listCollection.ConfigFile))
            {
                return true;
            }
            Match match = Regex.Match(Path.GetFileName(listCollection.ConfigFile), @"_v(\d+)\.cfg$", RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return true;
            }
            int configVersion;
            if (!int.TryParse(match.Groups[1].Value, out configVersion)
                || configVersion == listCollection.Version)
            {
                return true;
            }
            DialogResult result = MessageBox.Show(
                "Version/config mismatch!\n\nElements version: " + listCollection.Version
                + "\nConfig file: " + Path.GetFileName(listCollection.ConfigFile)
                + " (version " + configVersion + ")"
                + "\n\nSaving through the wrong layout can corrupt the file. Save anyway?",
                "FWEledit - version mismatch",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            return result == DialogResult.Yes;
        }

        private static bool ConfirmValidatorWarnings(eListCollection listCollection, Action<string, Exception> logError)
        {
            List<string> issues = new List<string>();
            try
            {
                ElementsValidationService validator = new ElementsValidationService();
                issues.AddRange(validator.ValidateSkills(listCollection));
                issues.AddRange(validator.ValidateProperties(listCollection));
                issues.AddRange(validator.ValidateTomeProperties(listCollection));
                issues.AddRange(validator.ValidateProbabilities(listCollection));
            }
            catch (Exception ex)
            {
                if (logError != null)
                {
                    logError("ConfirmValidatorWarnings", ex);
                }
                DialogResult failResult = MessageBox.Show(
                    "Validators could not finish: " + ex.Message + "\n\nSave anyway?",
                    "FWEledit - validation warning",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                return failResult == DialogResult.Yes;
            }
            if (issues.Count == 0)
            {
                return true;
            }
            int shown = Math.Min(issues.Count, 20);
            string text = issues.Count + " validation warning(s). First " + shown + ":\n\n"
                + string.Join("\n", issues.GetRange(0, shown).ToArray())
                + "\n\nSave anyway?";
            DialogResult result = MessageBox.Show(text, "FWEledit - validation warnings",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            return result == DialogResult.Yes;
        }
    }
}
