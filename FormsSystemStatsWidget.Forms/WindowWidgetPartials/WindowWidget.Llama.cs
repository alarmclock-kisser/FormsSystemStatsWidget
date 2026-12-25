using FormsSystemStatsWidget.Core;
using Microsoft.VisualBasic;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace FormsSystemStatsWidget.Forms
{
    public partial class WindowWidget
    {
        [GeneratedRegex(@" (?=-)")]
        private static partial Regex ArgsSplitRegex();

        /// <summary>
        /// Binds the loop-detection ToolStrip controls to the current LoopDetectionConfig values.
        /// Call this after InitializeComponent() so the controls exist.
        /// </summary>
        private void HookLoopDetectionMenuEvents()
        {
            // Loop detection toggle
            toolStripMenuItem_loopDetectionEnabled.Checked = this._loopDetectionService.GetConfig().Enabled;
            toolStripMenuItem_loopDetectionEnabled.CheckedChanged += (s, e) =>
            {
                var cfg = this._loopDetectionService.GetConfig();
                cfg.Enabled = toolStripMenuItem_loopDetectionEnabled.Checked;
                this.ApplyLoopDetectionConfig(cfg);
            };

            // Trigger after
            toolStripTextBox_triggerAfter.Text = this._loopDetectionService.GetConfig().TriggerAfter.ToString();

            // Detection window
            toolStripTextBox_detectionWindow.Text = this._loopDetectionService.GetConfig().DetectionWindow.ToString();

            // Similarity threshold
            toolStripTextBox_similarityThreshold.Text = this._loopDetectionService.GetConfig().SimilarityThreshold.ToString("F2");

            // Interjection enabled
            toolStripMenuItem_interjectionEnabled.Checked = this._loopDetectionService.GetConfig().InterjectionEnabled;
            toolStripMenuItem_interjectionEnabled.CheckedChanged += (s, e) =>
            {
                var cfg = this._loopDetectionService.GetConfig();
                cfg.InterjectionEnabled = toolStripMenuItem_interjectionEnabled.Checked;
                this.ApplyLoopDetectionConfig(cfg);
            };

            // Interjection message
            toolStripTextBox_interjectionMessage.Text = this._loopDetectionService.GetConfig().InterjectionMessage;

            // Max interjections
            toolStripTextBox_maxInterjections.Text = this._loopDetectionService.GetConfig().MaxInterjections.ToString();

            // Abort enabled
            toolStripMenuItem_abortEnabled.Checked = this._loopDetectionService.GetConfig().AbortEnabled;
            toolStripMenuItem_abortEnabled.CheckedChanged += (s, e) =>
            {
                var cfg = this._loopDetectionService.GetConfig();
                cfg.AbortEnabled = toolStripMenuItem_abortEnabled.Checked;
                this.ApplyLoopDetectionConfig(cfg);
            };

            // Abort after interjections
            toolStripTextBox_abortAfterInterjections.Text = this._loopDetectionService.GetConfig().AbortAfterInterjections.ToString();
        }

        private void toolStripTextBox_triggerAfter_KeyDown(object? sender, KeyEventArgs e) =>
            this.ApplyLoopIntegerInput(toolStripTextBox_triggerAfter, e, value => this._loopDetectionService.GetConfig().TriggerAfter = value, 2, 100);

        private void toolStripTextBox_detectionWindow_KeyDown(object? sender, KeyEventArgs e) =>
            this.ApplyLoopIntegerInput(toolStripTextBox_detectionWindow, e, value => this._loopDetectionService.GetConfig().DetectionWindow = value, 2, 100);

        private void toolStripTextBox_similarityThreshold_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }
            e.Handled = true;
            e.SuppressKeyPress = true;
            string text = toolStripTextBox_similarityThreshold.Text.Trim();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) &&
                !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || value is < 0 or > 1)
            {
                toolStripTextBox_similarityThreshold.Text = this._loopDetectionService.GetConfig().SimilarityThreshold.ToString("0.##", CultureInfo.CurrentCulture);
                return;
            }
            this._loopDetectionService.GetConfig().SimilarityThreshold = value;
            this.toolStripTextBox_similarityThreshold.Text = value.ToString("0.##", CultureInfo.CurrentCulture);
            this.ApplyLoopDetectionConfig(this._loopDetectionService.GetConfig());
        }

        private void toolStripTextBox_interjectionMessage_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }
            e.Handled = true;
            e.SuppressKeyPress = true;
            if (!string.IsNullOrWhiteSpace(toolStripTextBox_interjectionMessage.Text))
            {
                this._loopDetectionService.GetConfig().InterjectionMessage = toolStripTextBox_interjectionMessage.Text.Trim();
                this.ApplyLoopDetectionConfig(this._loopDetectionService.GetConfig());
            }
            else
            {
                toolStripTextBox_interjectionMessage.Text = this._loopDetectionService.GetConfig().InterjectionMessage;
            }
        }

        private void toolStripTextBox_maxInterjections_KeyDown(object? sender, KeyEventArgs e) =>
            this.ApplyLoopIntegerInput(toolStripTextBox_maxInterjections, e, value => this._loopDetectionService.GetConfig().MaxInterjections = value, 1, 20);

        private void toolStripTextBox_abortAfterInterjections_KeyDown(object? sender, KeyEventArgs e) =>
            this.ApplyLoopIntegerInput(toolStripTextBox_abortAfterInterjections, e, value => this._loopDetectionService.GetConfig().AbortAfterInterjections = value, 1, 20);

        private void ApplyLoopIntegerInput(ToolStripTextBox textBox, KeyEventArgs e, Action<int> assign, int minimum, int maximum)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }
            e.Handled = true;
            e.SuppressKeyPress = true;
            if (!int.TryParse(textBox.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out int value) || value < minimum || value > maximum)
            {
                textBox.Text = textBox == toolStripTextBox_triggerAfter
                    ? this._loopDetectionService.GetConfig().TriggerAfter.ToString(CultureInfo.CurrentCulture)
                    : textBox == toolStripTextBox_detectionWindow
                        ? this._loopDetectionService.GetConfig().DetectionWindow.ToString(CultureInfo.CurrentCulture)
                        : textBox == toolStripTextBox_maxInterjections
                            ? this._loopDetectionService.GetConfig().MaxInterjections.ToString(CultureInfo.CurrentCulture)
                            : this._loopDetectionService.GetConfig().AbortAfterInterjections.ToString(CultureInfo.CurrentCulture);
                return;
            }
            assign(value);
            this.ApplyLoopDetectionConfig(this._loopDetectionService.GetConfig());
        }

        private void ApplyLoopDetectionConfig(LoopDetectionConfig config)
        {
            this._loopDetectionService.SetConfig(config);
            LlamaOllamaBridge.LoopDetectionConfig = config;
            this._persistentSettings.LoopDetectionEnabled = config.Enabled;
            this._persistentSettings.LoopDetectionTriggerAfter = config.TriggerAfter;
            this._persistentSettings.LoopDetectionWindow = config.DetectionWindow;
            this._persistentSettings.LoopDetectionSimilarityThreshold = config.SimilarityThreshold;
            this._persistentSettings.LoopInterjectionEnabled = config.InterjectionEnabled;
            this._persistentSettings.LoopInterjectionMessage = config.InterjectionMessage;
            this._persistentSettings.LoopMaxInterjections = config.MaxInterjections;
            this._persistentSettings.LoopAbortEnabled = config.AbortEnabled;
            this._persistentSettings.LoopAbortAfterInterjections = config.AbortAfterInterjections;
            this.SavePersistentSettings();
        }


        private async void rerouteAPILlamacppOllamaToolStripMenuItem_CheckedChanged(object? sender, EventArgs e)
        {
            var menuItem = (ToolStripMenuItem?) sender;
            if (menuItem == null)
            {
                return;
            }
            menuItem.Enabled = false;

            // Invoke if required
            if (this.InvokeRequired)
            {
                this.Invoke(new Action(() => this.rerouteAPILlamacppOllamaToolStripMenuItem_CheckedChanged(sender, e)));
                return;
            }

            if (menuItem.Checked)
            {
                await this.EnableBridgeRouteAsync(menuItem);
            }
            else
            {
                this.DisableBridgeRoute();
            }

            menuItem.Enabled = true;
        }

        private async Task EnableBridgeRouteAsync(ToolStripMenuItem menuItem) 
        {
            var cur = this.Cursor;
            this.Cursor = Cursors.WaitCursor; 

            string apiUrl = this.toolStripTextBox_openAiApiUrl.Text.Trim();
            int llamaPort = int.TryParse(this.toolStripTextBox_llamacppPort.Text.Trim(), out int parsedLlamaPort) ? parsedLlamaPort : 8080;
            this.toolStripTextBox_llamacppPort.Text = llamaPort.ToString();
            int ollamaPort = int.TryParse(this.toolStripTextBox_ollamaPort.Text.Trim(), out int parsedOllamaPort) ? parsedOllamaPort : 11434;
            this.toolStripTextBox_ollamaPort.Text = ollamaPort.ToString();

            bool isStarted = await LlamaOllamaBridge.StartAsync(apiUrl, llamaPort, ollamaPort);
            this.Cursor = cur;
            this.ContextMenuStrip?.Close();

            if (isStarted)
            {
                // ASR front-end (soft): attach or start the ASR server when forwarding is enabled.
                await this.EnableAsrForwardingAsync();
                this.SetRoutingInfoLabel($"Port {llamaPort} to {ollamaPort}", Color.DarkGreen, true);
                return;
            }

            menuItem.CheckedChanged -= this.rerouteAPILlamacppOllamaToolStripMenuItem_CheckedChanged;
            menuItem.Checked = false;
            menuItem.CheckedChanged += this.rerouteAPILlamacppOllamaToolStripMenuItem_CheckedChanged;

            this.SetRoutingInfoLabel($"Port {llamaPort} to {ollamaPort} failed", Color.Red, true);
            if (!this.toolStripMenuItem_execModelLoadBat.Enabled)
            {
                this.toolStripMenuItem_execModelLoadBat.Text = $"'{LlamaOllamaBridge.DetectedModelName}-{LlamaOllamaBridge.QuantizationLevel}'";
            }
            else
            {
                this.toolStripMenuItem_execModelLoadBat.Text = "Execute Model Load .BAT";
            }

            string bridgeError = LlamaOllamaBridge.LastStartError;
            string message = string.IsNullOrWhiteSpace(bridgeError)
                ? $"Connection to llama-server (Port {llamaPort}) failed or Port {ollamaPort} is blocked!"
                : $"Connection setup failed:{Environment.NewLine}{bridgeError}";

            _ = MessageBox.Show(message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void DisableBridgeRoute()
        {
            LlamaOllamaBridge.Stop();

            // Coupled ASR shutdown: detach the transcriber and stop the ASR process
            // when the widget started it (an externally attached server stays running).
            LlamaAsrTranscriber.AsrPort = 0;
            this.StopTrackedAsrServerProcess();

            this.SetRoutingInfoLabel("Port ----- to -----", Color.Black, false);
        }

        private void SetRoutingInfoLabel(string text, Color color, bool visible)
        {
            this.label_routingPortsInfo.Text = text;
            this.label_routingPortsInfo.ForeColor = color;
            this.label_routingPortsInfo.Visible = visible;
        }

        private void openDebugConsoleToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (this._debugConsoleForm == null || this._debugConsoleForm.IsDisposed)
            {
                this._debugConsoleForm = new DebugConsoleForm();
                this._debugConsoleForm.FormClosed += (_, _) => this._debugConsoleForm = null;
                this._debugConsoleForm.TopMost = this.alwaysOnTopToolStripMenuItem.Checked;

                Point openPosition = new(this.Left + this.Width + 8, this.Top);
                this._debugConsoleForm.Location = openPosition;
                this._debugConsoleForm.Show();

                this._debugConsoleForm.ClearLogs();
                string[] recentEntries = Logger.GetRecentEntries();
                foreach (string recentEntry in recentEntries)
                {
                    this._debugConsoleForm.AppendLogLine(recentEntry);
                }

                this._debugConsoleForm.AppendLogLine("Debug-Console opened. (Formatted Logging: " + LlamaOllamaBridge.EnableFormattedLogging + ", Raw Chunk Logging: " + LlamaOllamaBridge.EnableRawChunkLogging + ", Log Generation Speed: " + this.toolStripMenuItem_logGenerationSpeed.Checked + ")");
            }
            else
            {
                this._debugConsoleForm.Close();
                this._debugConsoleForm = null;
            }
        }

        private void toolStripMenuItem_visuallyFormatLog_Click(object sender, EventArgs e)
        {
            LlamaOllamaBridge.EnableFormattedLogging = this.toolStripMenuItem_visuallyFormatLog.Checked;
            this._persistentSettings.DebugConsoleFormattedLog = this.toolStripMenuItem_visuallyFormatLog.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_includeRawChunksLog_Click(object sender, EventArgs e)
        {
            LlamaOllamaBridge.EnableRawChunkLogging = this.toolStripMenuItem_includeRawChunksLog.Checked;
            this._persistentSettings.DebugConsoleIncludeRawChunks = this.toolStripMenuItem_includeRawChunksLog.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_modelsDirectory_Click(object? sender, EventArgs e)
        {
            string currentPath = (this._persistentSettings.GgufModelDirectory ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(currentPath))
            {
                currentPath = LlamaCppModelLoader.GgufModelsDirectory ?? string.Empty;
            }

            string initialPath = Directory.Exists(currentPath)
                ? Path.GetFullPath(currentPath)
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

            using var dialog = new FolderBrowserDialog
            {
                Description = "Select the GGUF models directory",
                UseDescriptionForTitle = true,
                SelectedPath = initialPath,
                ShowNewFolderButton = false
            };

            // Keep the context menu from swallowing the dialog on some hosts.
            this.contextMenuStrip_widget?.Close(ToolStripDropDownCloseReason.ItemClicked);

            DialogResult result = dialog.ShowDialog(this);
            if (result != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            {
                return;
            }

            this.ApplyGgufModelsDirectory(dialog.SelectedPath, showError: true);
        }

        private bool ApplyGgufModelsDirectory(string path, bool showError)
        {
            string trimmed = (path ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || !Directory.Exists(trimmed))
            {
                if (showError)
                {
                    _ = MessageBox.Show(this, "The selected directory does not exist. Please choose a valid folder.", "Invalid Directory", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }

                return false;
            }

            string fullPath = Path.GetFullPath(trimmed);
            LlamaCppModelLoader.GgufModelsDirectory = fullPath;
            this.RefreshGgufModels();

            this._persistentSettings.GgufModelDirectory = fullPath;
            this.SavePersistentSettings();
            return true;
        }


        // Load llama-server.exe GGUF model
        private void toolStripMenuItem_loadLlamaCppServer_Click(object? sender, EventArgs e)
        {
            string? selectedModel = this.toolStripComboBox_ggufModels.SelectedItem as string ?? this.toolStripComboBox_ggufModels.Text.Trim();
            this.ContextMenuStrip?.Close();
            if (string.IsNullOrEmpty(selectedModel))
            {
                _ = MessageBox.Show(this, "No model selected. Please select a model from the dropdown list.", "No Model Selected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var selectedModelEntry = LlamaCppModelLoader.GetModel(selectedModel);
            if (selectedModelEntry == null)
            {
                _ = MessageBox.Show(this, $"The selected model could not be found:\n{selectedModel}", "Model File Not Found", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            string? loadError = LlamaCppModelLoader.GetModelLoadError(selectedModelEntry);
            if (loadError != null)
            {
                _ = MessageBox.Show(this, loadError, "Cannot Load Model", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            selectedModel = selectedModelEntry.ModelFilePaths[0];

            if ((this.toolStripMenuItem_loadMmproj.Checked && selectedModelEntry.MmprojFilePath == null) ||
                (this.toolStripMenuItem_specDraft.Checked && selectedModelEntry.DraftModelFilePath == null))
            {
                _ = MessageBox.Show(this, "The selected MMProj or draft file is no longer available. Refresh the model list and try again.", "Cannot Load Model", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Persist the mmproj / spec-draft toggles
            this._persistentSettings.LoadMmproj = this.toolStripMenuItem_loadMmproj.Checked;
            this._persistentSettings.LoadSpecDraft = this.toolStripMenuItem_specDraft.Checked;
            this.SavePersistentSettings();

            string? mmprojFilePath = this.toolStripMenuItem_loadMmproj.Checked ? selectedModelEntry.MmprojFilePath : null;
            string? specDraftDir = this.toolStripMenuItem_specDraft.Checked && selectedModelEntry.DraftModelFilePath != null
                ? Path.GetDirectoryName(selectedModelEntry.DraftModelFilePath) : null;
            int specDraftNMax = int.TryParse(this.toolStripTextBox_specDraftNMax.Text.Trim(), out int parsedNMax) && parsedNMax > 0 ? parsedNMax : 3;
            float specDraftPMin = float.TryParse(this.toolStripTextBox_specDraftPMin.Text.Trim(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float parsedPMin) ? parsedPMin : 0.1f;

            int contextSize = this.toolStripTextBox_contextSize.Text.Trim() != "" && int.TryParse(this.toolStripTextBox_contextSize.Text.Trim(), out int parsedContextSize) ? parsedContextSize : 8192;
            int batchSize = this.toolStripTextBox_batchSize.Text.Trim() != "" && int.TryParse(this.toolStripTextBox_batchSize.Text.Trim(), out int parsedBatchSize) ? parsedBatchSize : 1024;
            string splitMode = this.toolStripComboBox_splitMode.SelectedItem as string ?? "none";
            // Parse tensor split configuration from x, y, z, ... format into int[] (if mode is none => [])
            int[] tensorSplit = splitMode != "none" && this.toolStripTextBox_tensorSplit.Text.Trim() != "" ? this.toolStripTextBox_tensorSplit.Text.Trim().Split(',').Select(s => int.TryParse(s.Trim(), out int value) ? value : 0).Where(v => v > 0).ToArray() : [];
            bool flashAttention = this.toolStripMenuItem_flashAttention.Checked;
            int gpuLayersCount = this.toolStripTextBox_gpuLayersCount.Text.Trim() != "" && int.TryParse(this.toolStripTextBox_gpuLayersCount.Text.Trim(), out int parsedGpuLayerCount) ? parsedGpuLayerCount : 0;
            int numParallelSlots = this.toolStripTextBox_numberParallelSlots.Text.Trim() != "" && int.TryParse(this.toolStripTextBox_numberParallelSlots.Text.Trim(), out int parsedParallelSlots) ? parsedParallelSlots : 1;
            bool noWarmup = this.toolStripMenuItem_noWarmup.Checked;
            bool kvOffload = this.KVoffload_ToolStripMenuItem.Checked;
            bool fitMode = this.toolStripMenuItem_fitMode.Checked;
            bool thinking = this.toolStripMenuItem_thinking.Checked;
            int? reasoningBudget = this.toolStripTextBox_reasoningBudget.Text.Trim() != "" && int.TryParse(this.toolStripTextBox_reasoningBudget.Text.Trim(), out int parsedReasoningBudget) ? parsedReasoningBudget : null;
            float topP = this.toolStripTextBox_topP.Text.Trim() != "" && float.TryParse(this.toolStripTextBox_topP.Text.Trim(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float parsedTopP) ? parsedTopP : 0.9f;
            float minP = this.toolStripTextBox_minP.Text.Trim() != "" && float.TryParse(this.toolStripTextBox_minP.Text.Trim(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float parsedMinP) ? parsedMinP : 0.0f;
            int topK = this.toolStripTextBox_topK.Text.Trim() != "" && int.TryParse(this.toolStripTextBox_topK.Text.Trim(), out int parsedTopK) ? parsedTopK : 40;
            string kvCacheQuant = (this.toolStripComboBox_cacheType.SelectedItem as string ?? "f16").ToLowerInvariant();
            bool toolCalling = this.toolStripMenuItem_toolCalls.Checked;
            string additionalArgs = this.toolStripTextBox_additionalArgs.Text.Trim();

            // Persist the chosen values so subsequent model loads use them
            this._persistentSettings.UserTopP = topP;
            this._persistentSettings.UserMinP = minP;
            this._persistentSettings.UserTopK = topK;
            this.SavePersistentSettings();

            // Aggregate CMD call (Single Line)
            string? modelCommand = LlamaOllamaBridge.GetModelLoadCommand(selectedModel, mmprojFilePath, specDraftDir, specDraftNMax, specDraftPMin);
            if (modelCommand == null)
            {
                _ = MessageBox.Show(this, "The selected model files are no longer available.", "Cannot Load Model", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var sb = new StringBuilder(modelCommand + " ");
            _ = sb.Append($"-c {contextSize} ");
            _ = sb.Append($"-b {batchSize} ");
            _ = sb.Append($"-ub {(Math.Max((int) (batchSize / 4), 512))} ");
            if (splitMode != "none")
            {
                _ = sb.Append($"-sm {splitMode} ");
                if (tensorSplit.Length > 0)
                {
                    _ = sb.Append($"-ts {string.Join(",", tensorSplit)} ");
                }
            }
            _ = sb.Append("-fa " + (flashAttention ? "on " : "off "));
            _ = sb.Append("-ngl " + gpuLayersCount + " ");
            _ = sb.Append("-np " + numParallelSlots + " ");
            if (noWarmup)
            {
                _ = sb.Append("--no-warmup ");
            }
            if (kvOffload)
            {
                _ = sb.Append("--kv-offload ");
            }
            else
            {
                _ = sb.Append("--no-kv-offload ");
            }
            _ = sb.Append("-fit " + (fitMode ? "on " : "off "));
            if (thinking == false)
            {
                _ = sb.Append("--reasoning off ");
            }
            if (reasoningBudget.HasValue && thinking)
            {
                _ = sb.Append($"--reasoning-budget {reasoningBudget.Value} ");
            }
            if (toolCalling)
            {
                _ = sb.Append("--tools all ");
            }
            if (kvCacheQuant != "f16")
            {
                _ = sb.Append($"--cache-type-k {kvCacheQuant} ");
                _ = sb.Append($"--cache-type-v {kvCacheQuant} ");
            }
            if (!string.IsNullOrEmpty(additionalArgs))
            {
                _ = sb.Append(additionalArgs + " ");
            }

            // Add non-load args for inference (tempetrature etc.) as comment in BAT file
            string inferenceParams = $":: temperature={LlamaOllamaBridge.UserDefinedTemperature.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)} " + Environment.NewLine;
            inferenceParams += $":: repetition_penalty={LlamaOllamaBridge.UserDefinedRepetitionPenalty.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)} " + Environment.NewLine;
            inferenceParams += $":: presence_penalty={LlamaOllamaBridge.UserDefinedPresencePenalty.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)} " + Environment.NewLine;
            inferenceParams += $":: reasoning_effort={LlamaOllamaBridge.UserDefinedReasoningEffort ?? "xhigh"} " + Environment.NewLine;
            inferenceParams += $":: top_p={topP.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)} " + Environment.NewLine;
            inferenceParams += $":: min_p={minP.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)} " + Environment.NewLine;
            inferenceParams += $":: top_k={topK.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)} " + Environment.NewLine;
            inferenceParams += $":: reasoning_budget={reasoningBudget ?? 0} " + Environment.NewLine;

            // Generate the correct multiline format with the Windows line-continuation character (^)
            string command = sb.ToString().Trim();
            command = ArgsSplitRegex().Replace(command, " ^" + Environment.NewLine + " ");

            // Show the aggregated command in a MessageBox for confirmation
            DialogResult result = MessageBox.Show(this, $"The following command will be executed to start llama-server with the selected model and options:\n\n{command}\n\nDo you want to save the current configuration?\nPress Yes to save, No to proceed without saving, or Cancel to abort.", "Confirm Command", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (result == DialogResult.Cancel)
            {
                return;
            }

            LlamaOllamaBridge.ModelLoadArguments = sb.ToString().Trim();

            if (result == DialogResult.Yes)
            {
                // SFD with default file name "LOAD_[MODELNAME].BAT" and default directory to save in
                string batName = "LOAD_" + Path.GetFileNameWithoutExtension(selectedModel) + ".BAT";
                var dlg = new SaveFileDialog
                {
                    Title = "Save Model Load Configuration as Batch File",
                    Filter = "Batch Files (*.bat)|*.bat",
                    FileName = batName,
                    InitialDirectory = GetModelLoadBatsDirectory()
                };
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    try
                    {
                        // Write the header, the wrapped command + inference params, and the final "pause"
                        File.WriteAllText(dlg.FileName, $"@echo off{Environment.NewLine}title llama-server: {Path.GetFileNameWithoutExtension(selectedModel)}{Environment.NewLine}{command}{Environment.NewLine + Environment.NewLine}{inferenceParams}{Environment.NewLine}pause");
                        Logger.Log($" -- Saved batch file for loading model: {dlg.FileName} -- ");
                    }
                    catch (Exception ex)
                    {
                        _ = MessageBox.Show(this, $"Failed to save the batch file. Error: {ex.Message}", "Error Saving Batch File", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }

            try
            {
                // Clear logs
                this._debugConsoleForm?.ClearLogs();
                // Logger.Clear();

                this.StartLlamaServerProcess(sb.ToString().Trim());
            }
            catch (Exception ex)
            {
                _ = MessageBox.Show(this, $"Failed to start llama-server with the selected model. Error: {ex.Message}", "Error Starting Server", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void toolStripMenuItem_execModelLoadBat_Click(object? sender, EventArgs e)
        {
            this.ContextMenuStrip?.Close();
            if (!this.TryGetSelectedBatFilePath(out string batFilePath))
            {
                return;
            }

            try
            {
                // Read comment lines from the batch file to extract inference parameters and update the LlamaOllamaBridge properties accordingly (so they are applied when the user starts a new chat after loading the model with the BAT file)
                string[] lines = File.ReadAllLines(batFilePath);
                int commandStart = Array.FindIndex(lines, line => line.TrimStart().StartsWith("llama-server", StringComparison.OrdinalIgnoreCase));
                int commandEnd = Array.FindIndex(lines, commandStart < 0 ? 0 : commandStart, lines.Length - (commandStart < 0 ? 0 : commandStart), line => line.TrimStart().StartsWith("::", StringComparison.Ordinal));
                if (commandStart >= 0)
                {
                    int commandLineCount = commandEnd >= 0 ? commandEnd - commandStart : lines.Length - commandStart;
                    LlamaOllamaBridge.ModelLoadArguments = string.Join(" ", lines, commandStart, commandLineCount).Replace("^", string.Empty, StringComparison.Ordinal).Trim();
                }
                // Extract spec-draft parameters from the command lines (they live on the llama-server command, not in the :: comment block)
                string commandText = string.Join(" ", lines, commandStart, commandEnd >= 0 ? commandEnd - commandStart : lines.Length - commandStart).Replace("^", string.Empty, StringComparison.Ordinal);
                if (System.Text.RegularExpressions.Regex.IsMatch(commandText, @"--spec-draft-n-max\s+(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    string nMax = System.Text.RegularExpressions.Regex.Match(commandText, @"--spec-draft-n-max\s+(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Groups[1].Value;
                    this.toolStripTextBox_specDraftNMax.Text = nMax;
                    this._persistentSettings.SpecDraftNMax = int.Parse(nMax);
                }
                if (System.Text.RegularExpressions.Regex.IsMatch(commandText, @"--spec-draft-p-min\s+(\d+(?:\.\d+)?)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    string pMin = System.Text.RegularExpressions.Regex.Match(commandText, @"--spec-draft-p-min\s+(\d+(?:\.\d+)?)", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Groups[1].Value;
                    this.toolStripTextBox_specDraftPMin.Text = pMin;
                    this._persistentSettings.SpecDraftPMin = float.Parse(pMin, System.Globalization.CultureInfo.InvariantCulture);
                }
                this.SavePersistentSettings();

                string[] inferenceParamsLines = lines.Where(line => line.TrimStart().StartsWith("::")).ToArray();
                LlamaOllamaBridge.UserDefinedTemperature = inferenceParamsLines.Select(line => line.TrimStart().Substring(2).Trim()).Where(param => param.StartsWith("temperature=")).Select(param => param.Substring("temperature=".Length)).Select(value => float.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float temp) ? temp : 0.75f).FirstOrDefault();
                LlamaOllamaBridge.UserDefinedRepetitionPenalty = inferenceParamsLines.Select(line => line.TrimStart().Substring(2).Trim()).Where(param => param.StartsWith("repetition_penalty=")).Select(param => param.Substring("repetition_penalty=".Length)).Select(value => float.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float penalty) ? penalty : 1.1f).FirstOrDefault();
                LlamaOllamaBridge.UserDefinedPresencePenalty = inferenceParamsLines.Select(line => line.TrimStart().Substring(2).Trim()).Where(param => param.StartsWith("presence_penalty=")).Select(param => param.Substring("presence_penalty=".Length)).Select(value => float.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float penalty) ? penalty : 1.0f).FirstOrDefault();
                LlamaOllamaBridge.UserDefinedReasoningEffort = inferenceParamsLines.Select(line => line.TrimStart().Substring(2).Trim()).Where(param => param.StartsWith("reasoning_effort=")).Select(param => param.Substring("reasoning_effort=".Length)).FirstOrDefault() ?? "xhigh";
                LlamaOllamaBridge.UserDefinedTopP = inferenceParamsLines.Select(line => line.TrimStart().Substring(2).Trim()).Where(param => param.StartsWith("top_p=")).Select(param => param.Substring("top_p=".Length)).Select(value => float.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float topP) ? topP : 0.9f).FirstOrDefault();
                LlamaOllamaBridge.UserDefinedMinP = inferenceParamsLines.Select(line => line.TrimStart().Substring(2).Trim()).Where(param => param.StartsWith("min_p=")).Select(param => param.Substring("min_p=".Length)).Select(value => float.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float minP) ? minP : 0.0f).FirstOrDefault();
                LlamaOllamaBridge.UserDefinedTopK = inferenceParamsLines.Select(line => line.TrimStart().Substring(2).Trim()).Where(param => param.StartsWith("top_k=")).Select(param => param.Substring("top_k=".Length)).Select(value => int.TryParse(value, out int topK) ? topK : 40).FirstOrDefault();
                LlamaOllamaBridge.UserDefinedReasoningBudget = inferenceParamsLines.Select(line => line.TrimStart().Substring(2).Trim()).Where(param => param.StartsWith("reasoning_budget=")).Select(param => param.Substring("reasoning_budget=".Length)).Select(value => int.TryParse(value, out int reasoningBudget) ? reasoningBudget : 2048).FirstOrDefault();

                Logger.Log($"Loaded inference parameters from batch file: Temperature={LlamaOllamaBridge.UserDefinedTemperature}, RepetitionPenalty={LlamaOllamaBridge.UserDefinedRepetitionPenalty}, PresencePenalty={LlamaOllamaBridge.UserDefinedPresencePenalty}, ReasoningEffort={LlamaOllamaBridge.UserDefinedReasoningEffort}, TopP={LlamaOllamaBridge.UserDefinedTopP}, MinP={LlamaOllamaBridge.UserDefinedMinP}, TopK={LlamaOllamaBridge.UserDefinedTopK}, ReasoningBudget={LlamaOllamaBridge.UserDefinedReasoningBudget}");

                // Launch CMD with persisted window settings (position, size, font)
                this.StartCmdWithPersistedSettings(batFilePath);

                try
                {
                    File.SetLastWriteTimeUtc(batFilePath, DateTime.UtcNow);
                }
                catch (Exception ex)
                {
                    Logger.Log($"[Model Load BAT] Could not update last-used timestamp for '{batFilePath}': {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                _ = MessageBox.Show(this, $"Failed to execute the selected batch file. Error: {ex.Message}", "Error Executing Batch File", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private bool TryGetSelectedBatFilePath(out string batFilePath)
        {
            string? selectedBatName = this.toolStripComboBox_modelLoadBats.SelectedItem as string;
            if (string.IsNullOrEmpty(selectedBatName))
            {
                _ = MessageBox.Show(this, "No batch file selected. Please select a batch file from the dropdown list.", "No Batch File Selected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                batFilePath = string.Empty;
                return false;
            }

            batFilePath = Path.Combine(GetModelLoadBatsDirectory(), selectedBatName + ".BAT");
            if (!File.Exists(batFilePath))
            {
                _ = MessageBox.Show(this, $"The selected batch file does not exist:\n{batFilePath}", "Batch File Not Found", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Starts the batch file through cmd.exe so Windows can use the configured
        /// default terminal, then restores its window bounds when its title appears.
        /// </summary>
        private void StartCmdWithPersistedSettings(string batFilePath)
        {
            if (this.toolStripMenuItem_hideCmd.Checked)
            {
                this._activeCmdWindowTitle = null;
                this.StartCmdNormal(batFilePath);
                return;
            }

            string safeBatName = Regex.Replace(Path.GetFileNameWithoutExtension(batFilePath), "[^A-Za-z0-9_-]", "_");
            this._activeCmdWindowTitle = $"FSSWidget_{safeBatName}";
            System.Diagnostics.ProcessStartInfo startInfo = CreateTerminalStartInfo(batFilePath, this._activeCmdWindowTitle, this._persistentSettings);

            try
            {
                System.Diagnostics.Process? process = System.Diagnostics.Process.Start(startInfo);
                if (process is null)
                {
                    throw new InvalidOperationException("cmd.exe did not start.");
                }
                Logger.Log($"[CMD] Started batch file through cmd.exe (PID {process.Id}), window title '{this._activeCmdWindowTitle}'.");
                _ = System.Threading.Tasks.Task.Run(this.RestoreCmdWindowWhenReady);
            }
            catch (Exception ex)
            {
                Logger.Log($"[CMD] Could not start batch file through cmd.exe: {ex.Message}");
                this.StartCmdNormal(batFilePath);
            }
        }

        private async System.Threading.Tasks.Task RestoreCmdWindowWhenReady()
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                IntPtr handle = FindWindowByTitle(this._activeCmdWindowTitle);
                if (handle != IntPtr.Zero)
                {
                    this.RestoreCmdWindow(handle);
                    return;
                }
                await System.Threading.Tasks.Task.Delay(100).ConfigureAwait(false);
            }
            Logger.Log($"[CMD] Timed out waiting for console window '{this._activeCmdWindowTitle}'.");
        }

        private void RestoreCmdWindow(IntPtr handle)
        {
            Size size = this._persistentSettings.CmdWindowSize;
            Point position = this._persistentSettings.CmdWindowPosition;
            bool recoveredLegacyBounds = false;
            Screen[] screens = Screen.AllScreens;
            Screen screen = screens.FirstOrDefault(candidate => string.Equals(
                    candidate.DeviceName,
                    this._persistentSettings.CmdWindowMonitorDeviceName,
                    StringComparison.OrdinalIgnoreCase))
                ?? Screen.FromPoint(position);
            int dockState = this._persistentSettings.CmdWindowDockState;
            if (size.Width < 250 || size.Height < 200)
            {
                if (!TryRecoverLegacyCmdWindowBounds(position, size, out Rectangle recoveredBounds))
                {
                    Logger.Log($"[CMD] Ignoring invalid saved window size {size}; using the terminal's default geometry.");
                    return;
                }

                int recoveredDockState = GetDockStateFromBounds(recoveredBounds, screen.WorkingArea);
                if (recoveredDockState == 0)
                {
                    Logger.Log($"[CMD] Ignoring legacy window bounds that do not match a supported snap layout: {recoveredBounds}.");
                    return;
                }

                Logger.Log($"[CMD] Recovered legacy native RECT {recoveredBounds}; inferred dock state {recoveredDockState}.");
                position = recoveredBounds.Location;
                size = recoveredBounds.Size;
                dockState = recoveredDockState;
                recoveredLegacyBounds = true;
            }

            Rectangle bounds;
            Rectangle outerBounds;
            if (dockState != 0 &&
                GetWindowRect(handle, out NativeWindowRect outerNativeRect) &&
                DwmGetWindowAttribute(handle, DwmwaExtendedFrameBounds, out NativeWindowRect visibleNativeRect, (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeWindowRect>()) == 0)
            {
                bounds = GetCmdWindowRestoreBounds(position, size, dockState, screen.WorkingArea);
                if (!recoveredLegacyBounds)
                {
                    Rectangle savedOuterBounds = new(position, size);
                    Rectangle savedVisibleBounds = ConvertSavedOuterBoundsToVisibleBounds(
                        savedOuterBounds, outerNativeRect.ToRectangle(), visibleNativeRect.ToRectangle());
                    bounds = GetCmdWindowRestoreBoundsPreservingSavedSize(
                        savedVisibleBounds.Location, savedVisibleBounds.Size, dockState, screen.WorkingArea);
                }

                outerBounds = GetCmdWindowOuterRestoreBounds(
                    dockState, bounds, outerNativeRect.ToRectangle(), visibleNativeRect.ToRectangle());
            }
            else if (recoveredLegacyBounds || dockState != 0)
            {
                bounds = GetCmdWindowRestoreBounds(position, size, dockState, screen.WorkingArea);
                outerBounds = bounds;
            }
            else
            {
                bounds = GetCmdWindowRestoreBoundsPreservingSavedSize(position, size, dockState, screen.WorkingArea);
                outerBounds = bounds;
            }

            _ = SetWindowPos(handle, IntPtr.Zero, outerBounds.X, outerBounds.Y, outerBounds.Width, outerBounds.Height, SwpNoZOrder | SwpNoActivate);
            Logger.Log($"[CMD] Restored visible frame on {screen.DeviceName}: target={bounds}, hwnd={outerBounds}, dock={dockState}.");
        }

        internal static bool TryRecoverLegacyCmdWindowBounds(Point position, Size size, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            if (size.Width <= position.X || size.Height <= position.Y)
            {
                return false;
            }

            bounds = Rectangle.FromLTRB(position.X, position.Y, size.Width, size.Height);
            return bounds.Width >= 250 && bounds.Height >= 200;
        }

        internal static Rectangle GetCmdWindowRestoreBounds(Point position, Size size, int dockState, Rectangle workingArea)
        {
            if (dockState == 1)
            {
                return workingArea;
            }

            if (dockState == 2)
            {
                return new Rectangle(workingArea.Left, workingArea.Top, workingArea.Width / 2, workingArea.Height);
            }
            if (dockState == 3)
            {
                int snapWidth = workingArea.Width / 2;
                return new Rectangle(workingArea.Left + workingArea.Width - snapWidth, workingArea.Top, snapWidth, workingArea.Height);
            }
            if (dockState == 4)
            {
                return new Rectangle(workingArea.Left, workingArea.Top, workingArea.Width, workingArea.Height / 2);
            }
            if (dockState == 5)
            {
                int snapHeight = workingArea.Height / 2;
                return new Rectangle(workingArea.Left, workingArea.Top + workingArea.Height - snapHeight, workingArea.Width, snapHeight);
            }

            int width = Math.Min(size.Width, workingArea.Width);
            int height = Math.Min(size.Height, workingArea.Height);
            int x = Math.Clamp(position.X, workingArea.Left, workingArea.Right - width);
            int y = Math.Clamp(position.Y, workingArea.Top, workingArea.Bottom - height);
            return new Rectangle(x, y, width, height);
        }

        internal static Rectangle GetCmdWindowRestoreBoundsPreservingSavedSize(Point position, Size size, int dockState, Rectangle workingArea)
        {
            if (dockState == 0)
            {
                return GetCmdWindowRestoreBounds(position, size, dockState, workingArea);
            }

            if (dockState == 1)
            {
                return workingArea;
            }

            int width = Math.Clamp(size.Width, 1, workingArea.Width);
            int height = Math.Clamp(size.Height, 1, workingArea.Height);
            int x = Math.Clamp(position.X, workingArea.Left, workingArea.Right - width);
            int y = Math.Clamp(position.Y, workingArea.Top, workingArea.Bottom - height);

            return dockState switch
            {
                2 => new Rectangle(workingArea.Left, y, width, height),
                3 => new Rectangle(workingArea.Right - width, y, width, height),
                4 => new Rectangle(x, workingArea.Top, width, height),
                5 => new Rectangle(x, workingArea.Bottom - height, width, height),
                _ => GetCmdWindowRestoreBounds(position, size, dockState, workingArea)
            };
        }

        internal static Rectangle ConvertSavedOuterBoundsToVisibleBounds(Rectangle savedOuterBounds, Rectangle currentOuterBounds, Rectangle currentVisibleBounds)
        {
            int leftInset = currentVisibleBounds.Left - currentOuterBounds.Left;
            int topInset = currentVisibleBounds.Top - currentOuterBounds.Top;
            int rightInset = currentOuterBounds.Right - currentVisibleBounds.Right;
            int bottomInset = currentOuterBounds.Bottom - currentVisibleBounds.Bottom;
            return Rectangle.FromLTRB(
                savedOuterBounds.Left + leftInset,
                savedOuterBounds.Top + topInset,
                savedOuterBounds.Right - rightInset,
                savedOuterBounds.Bottom - bottomInset);
        }

        internal static int GetCmdWindowDockStateFromBounds(Rectangle bounds, Rectangle workingArea)
        {
            if (workingArea.Width <= 0 || workingArea.Height <= 0)
            {
                return 0;
            }

            int tolerance = Math.Max(10, SystemInformation.BorderSize.Width * 2);
            bool atLeft = Math.Abs(bounds.Left - workingArea.Left) <= tolerance;
            bool atRight = Math.Abs(bounds.Right - workingArea.Right) <= tolerance;
            bool atTop = Math.Abs(bounds.Top - workingArea.Top) <= tolerance;
            bool atBottom = Math.Abs(bounds.Bottom - workingArea.Bottom) <= tolerance;
            if (atLeft && atRight && atTop && atBottom)
            {
                return 1;
            }

            double horizontalCoverage = (double)bounds.Width / workingArea.Width;
            double verticalCoverage = (double)bounds.Height / workingArea.Height;
            if (verticalCoverage >= 0.5 && verticalCoverage >= horizontalCoverage)
            {
                if (atLeft)
                {
                    return 2;
                }
                if (atRight)
                {
                    return 3;
                }
            }

            if (horizontalCoverage >= 0.5 && horizontalCoverage > verticalCoverage)
            {
                if (atTop)
                {
                    return 4;
                }
                if (atBottom)
                {
                    return 5;
                }
            }

            return 0;
        }

        internal static Rectangle ConvertNativeWindowRect(int left, int top, int right, int bottom) =>
            Rectangle.FromLTRB(left, top, right, bottom);

        internal static Rectangle ExpandOuterBoundsForVisibleTarget(Rectangle visibleTarget, Rectangle currentOuter, Rectangle currentVisible)
        {
            int leftInset = currentVisible.Left - currentOuter.Left;
            int topInset = currentVisible.Top - currentOuter.Top;
            int rightInset = currentOuter.Right - currentVisible.Right;
            int bottomInset = currentOuter.Bottom - currentVisible.Bottom;
            return Rectangle.FromLTRB(
                visibleTarget.Left - leftInset,
                visibleTarget.Top - topInset,
                visibleTarget.Right + rightInset,
                visibleTarget.Bottom + bottomInset);
        }

        internal static Rectangle GetCmdWindowOuterRestoreBounds(int dockState, Rectangle targetBounds, Rectangle currentOuter, Rectangle currentVisible) =>
            dockState == 0 ? targetBounds : ExpandOuterBoundsForVisibleTarget(targetBounds, currentOuter, currentVisible);

        private void StartCmdNormal(string batFilePath)
        {
            string fullPath = Path.GetFullPath(batFilePath);
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = $"/c call \"{fullPath}\"",
                UseShellExecute = false,
                CreateNoWindow = this.toolStripMenuItem_hideCmd.Checked,
                WindowStyle = this.toolStripMenuItem_hideCmd.Checked
                    ? System.Diagnostics.ProcessWindowStyle.Hidden
                    : System.Diagnostics.ProcessWindowStyle.Normal
            };
            _ = System.Diagnostics.Process.Start(startInfo);
        }

        internal static System.Diagnostics.ProcessStartInfo CreateTerminalStartInfo(string batFilePath, string windowTitle, WidgetPersistentSettings settings)
        {
            string fullPath = Path.GetFullPath(batFilePath);
            string windowsTerminal = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "wt.exe");
            if (File.Exists(windowsTerminal))
            {
                var terminalStartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = windowsTerminal,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                terminalStartInfo.ArgumentList.Add("-w");
                terminalStartInfo.ArgumentList.Add("new");
                if (settings.CmdWindowPosition != Point.Empty)
                {
                    terminalStartInfo.ArgumentList.Add("--pos");
                    terminalStartInfo.ArgumentList.Add($"{settings.CmdWindowPosition.X},{settings.CmdWindowPosition.Y}");
                }
                terminalStartInfo.ArgumentList.Add("new-tab");
                terminalStartInfo.ArgumentList.Add("--title");
                terminalStartInfo.ArgumentList.Add(windowTitle);
                terminalStartInfo.ArgumentList.Add("--suppressApplicationTitle");
                terminalStartInfo.ArgumentList.Add("cmd.exe");
                terminalStartInfo.ArgumentList.Add("/c");
                terminalStartInfo.ArgumentList.Add($"call \"{fullPath}\"");
                return terminalStartInfo;
            }

            return new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = $"/c title {windowTitle} & call \"{fullPath}\"",
                UseShellExecute = false,
                CreateNoWindow = false,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Normal
            };
        }

        /// <summary>
        /// Saves the visible console geometry while the console is still available.
        /// </summary>
        private void SaveCmdWindowSettings()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(this._activeCmdWindowTitle))
                {
                    return;
                }

                IntPtr handle = FindWindowByTitle(this._activeCmdWindowTitle);
                if (handle == IntPtr.Zero || !GetWindowRect(handle, out NativeWindowRect nativeRect))
                {
                    return;
                }

                Rectangle rect = nativeRect.ToRectangle();
                if (rect.Width < 250 || rect.Height < 200)
                {
                    Logger.Log($"[CMD] Ignoring implausible window bounds: {rect}.");
                    return;
                }

                Rectangle dockDetectionBounds = rect;
                if (DwmGetWindowAttribute(handle, DwmwaExtendedFrameBounds, out NativeWindowRect visibleNativeRect, (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeWindowRect>()) == 0)
                {
                    dockDetectionBounds = visibleNativeRect.ToRectangle();
                }

                var position = new Point(rect.X, rect.Y);
                var size = new Size(rect.Width, rect.Height);
                int monitorId = this.GetMonitorIdFromLocation(dockDetectionBounds.Location);
                int dockState = GetCmdWindowDockStateFromBounds(dockDetectionBounds, Screen.FromRectangle(dockDetectionBounds).WorkingArea);
                string monitorDeviceName = Screen.FromRectangle(dockDetectionBounds).DeviceName;
                if (this._persistentSettings.CmdWindowPosition != position ||
                    this._persistentSettings.CmdWindowSize != size ||
                    this._persistentSettings.CmdWindowMonitorId != monitorId ||
                    this._persistentSettings.CmdWindowDockState != dockState ||
                    !string.Equals(this._persistentSettings.CmdWindowMonitorDeviceName, monitorDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    this._persistentSettings.CmdWindowPosition = position;
                    this._persistentSettings.CmdWindowSize = size;
                    this._persistentSettings.CmdWindowMonitorId = monitorId;
                    this._persistentSettings.CmdWindowDockState = dockState;
                    this._persistentSettings.CmdWindowMonitorDeviceName = monitorDeviceName;
                    WidgetPersistentSettingsStore.Save(this._persistentSettings);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[CMD] Failed to save window settings: {ex.Message}");
            }
        }

        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint DwmwaExtendedFrameBounds = 9;

        private delegate bool EnumWindowsCallback(IntPtr handle, IntPtr parameter);

        private static IntPtr FindWindowByTitle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return IntPtr.Zero;
            }

            IntPtr found = IntPtr.Zero;
            EnumWindows((handle, _) =>
            {
                var text = new StringBuilder(512);
                _ = GetWindowText(handle, text, text.Capacity);
                if (text.ToString().Contains(title, StringComparison.OrdinalIgnoreCase))
                {
                    found = handle;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct NativeWindowRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public readonly Rectangle ToRectangle() => ConvertNativeWindowRect(this.Left, this.Top, this.Right, this.Bottom);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out NativeWindowRect lpRect);

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out NativeWindowRect value, uint size);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        private void ToolStripMenuItem_killLlamaServer_Click(object? sender, EventArgs e)
        {
            try
            {
                this.StopTrackedLlamaServerProcess();
                this.StopTrackedAsrServerProcess();
                int? killed = WidgetStatics.KillLlamaServerProcesses();
                Logger.Log($"[WindowWidget] Killed {killed} llama-server process(es).");
                this.rerouteAPILlamacppOllamaToolStripMenuItem.Checked = false;
                this.ContextMenuStrip?.Close();
            }
            catch (Exception ex)
            {
                _ = MessageBox.Show(this, $"Failed to kill llama-server processes. Error: {ex.Message}", "Error Killing Processes", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void toolStripMenuItem_killOnnxGenaiServer_Click(object? sender, EventArgs e)
        {
            try
            {
                List<Process> processes = WidgetStatics.GetOnnxGenaiServerProcesses();
                int? killed = WidgetStatics.KillOnnxGenaiServerProcesses(processes);
                this.StopTrackedOnnxGenaiServerProcess();
                Logger.Log($"[WindowWidget] Killed {killed} ONNX-GenAI Server process(es).");
                this.ContextMenuStrip?.Close();
            }
            catch (Exception ex)
            {
                _ = MessageBox.Show(this, $"Failed to kill ONNX-GenAI Server processes. Error: {ex.Message}", "Error Killing Processes", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void StartLlamaServerProcess(string fullCommand)
        {
            Logger.Clear();

            if (string.IsNullOrWhiteSpace(fullCommand))
            {
                throw new InvalidOperationException("llama-server command is empty.");
            }

            this.StopTrackedLlamaServerProcess();

            var cur = this.Cursor;
            this.Cursor = Cursors.WaitCursor;

            string trimmed = fullCommand.Trim();
            const string executableName = "llama-server";
            string arguments = trimmed.StartsWith(executableName + " ", StringComparison.OrdinalIgnoreCase)
                ? trimmed[(executableName.Length + 1)..]
                : string.Empty;

            // Detailed start tracing: the exact command line is the first thing to
            // check when a model load fails (wrong -c, missing --jinja, bad path).
            Logger.LogCallWithArgs("[Llama] Starting llama-server process",
                ("executable", executableName),
                ("arguments", arguments),
                ("captureOutput", true));

            // Always redirect the stream so tokens/sec can be parsed at any time.
            // Windows does not allow attaching to it later.
            bool captureOutput = true;
            bool hideCmd = this.toolStripMenuItem_hideCmd.Checked;

            var startInfo = this.CreateLlamaServerStartInfo(executableName, arguments, captureOutput);

            this._llamaServerProcess = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            if (captureOutput)
            {
                this._llamaServerProcess.OutputDataReceived += this.HandleLlamaServerOutputDataReceived;
                this._llamaServerProcess.ErrorDataReceived += this.HandleLlamaServerOutputDataReceived;
            }

            if (!this._llamaServerProcess.Start())
            {
                throw new InvalidOperationException("llama-server process could not be started.");
            }

            Logger.LogCallWithArgs("[Llama] llama-server process started", ("pid", this._llamaServerProcess.Id));

            this.OpenDebugConsoleIfRequested(hideCmd);

            if (captureOutput)
            {
                this._llamaServerProcess.BeginOutputReadLine();
                this._llamaServerProcess.BeginErrorReadLine();
            }

            this.Cursor = cur;
        }

        private ProcessStartInfo CreateLlamaServerStartInfo(string executableName, string arguments, bool captureOutput)
        {
            return new ProcessStartInfo
            {
                FileName = executableName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = captureOutput,
                RedirectStandardError = captureOutput,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
        }

        private void OpenDebugConsoleIfRequested(bool hideCmd)
        {
            if (hideCmd)
            {
                return;
            }

            this.Invoke((System.Windows.Forms.MethodInvoker) delegate
            {
                if (this._debugConsoleForm == null || this._debugConsoleForm.IsDisposed)
                {
                    this.openDebugConsoleToolStripMenuItem_Click(this, EventArgs.Empty);
                }
            });
        }

        private void HandleLlamaServerOutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            string? line = e.Data;
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            // If the user did not want to hide the console, route llama-server output
            // into the internal debug console instead.
            if (!this.toolStripMenuItem_hideCmd.Checked)
            {
                Logger.Log(line);
            }

            if (!TryExtractTokensPerSecondFromLlamaOutput(line, out double tokensPerSecond))
            {
                return;
            }

            this._lastStdOutTokensPerSecond = tokensPerSecond;
            this._lastStdOutTokensPerSecondUtc = DateTime.UtcNow;

            // This always runs in the background. If "Show tokens/s" is disabled,
            // the UI simply does not read the value. When enabled, the value is ready.
            LlamaServerStats.UpdateGenerationSpeed((float) tokensPerSecond);
        }

        private static bool TryExtractTokensPerSecondFromLlamaOutput(string line, out double tokensPerSecond)
        {
            tokensPerSecond = 0d;

            // Bug fix: GeneratedRegex produces a method, so () is required.
            Match match = TokensPerSecondRegex.Match(line);
            if (!match.Success)
            {
                return false;
            }

            // Bug fix: Use Groups[1] because the regex uses `([\d.]+)` without a named group.
            if (!double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedValue))
            {
                return false;
            }

            if (parsedValue <= 0.01d)
            {
                return false;
            }

            tokensPerSecond = parsedValue;
            return true;
        }


        private void StopTrackedLlamaServerProcess()
        {
            if (this._llamaServerProcess == null)
            {
                return;
            }

            try
            {
                this._llamaServerProcess.OutputDataReceived -= this.HandleLlamaServerOutputDataReceived;
                this._llamaServerProcess.ErrorDataReceived -= this.HandleLlamaServerOutputDataReceived;
            }
            catch
            {
            }

            try
            {
                if (!this._llamaServerProcess.HasExited)
                {
                    this._llamaServerProcess.Kill(true);
                }
            }
            catch
            {
            }

            try
            {
                this._llamaServerProcess.Dispose();
            }
            catch
            {
            }

            this._llamaServerProcess = null;
        }



        private void toolStripComboBox_splitMode_SelectedChanged(object sender, EventArgs e)
        {
            string? selectedSplitMode = this.toolStripComboBox_splitMode.SelectedItem as string;
            if (selectedSplitMode == null || selectedSplitMode == "none")
            {
                this.toolStripMenuItem_tensorSplit.Enabled = false;
                this.toolStripTextBox_tensorSplit.Enabled = false;
                this.toolStripTextBox_tensorSplit.Text = "";
            }
            else
            {
                this.toolStripMenuItem_tensorSplit.Enabled = true;
                this.toolStripTextBox_tensorSplit.Enabled = true;
                this.ApplyDefaultTensorSplitFromGpuVram();
            }
        }

        private void ApplyDefaultTensorSplitFromGpuVram()
        {
            long gpu1VramGb = this.Gpu != null ? (long) Math.Round(this.Gpu.GetTotalVramBytes() / 1_073_741_824.0) : 0;
            long gpu2VramGb = this.Gpu2 != null ? (long) Math.Round(this.Gpu2.GetTotalVramBytes() / 1_073_741_824.0) : 0;
            this.toolStripTextBox_tensorSplit.Text = gpu1VramGb > 0 && gpu2VramGb > 0
                ? $"{gpu1VramGb},{gpu2VramGb}"
                : string.Empty;
        }

        private void toolStripMenuItem_loadMmproj_Click(object? sender, EventArgs e)
        {
            this._persistentSettings.LoadMmproj = this.toolStripMenuItem_loadMmproj.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_specDraft_Click(object? sender, EventArgs e)
        {
            this._persistentSettings.LoadSpecDraft = this.toolStripMenuItem_specDraft.Checked;
            this.SavePersistentSettings();
        }

        private void RefreshGgufModels()
        {
            string? previous = this.toolStripComboBox_ggufModels.SelectedItem as string;
            bool mmprojChecked = this.toolStripMenuItem_loadMmproj.Checked;
            bool draftChecked = this.toolStripMenuItem_specDraft.Checked;
            bool hadMmproj = this.toolStripMenuItem_loadMmproj.Enabled;
            bool hadDraft = this.toolStripMenuItem_specDraft.Enabled;
            string[] models = LlamaCppModelLoader.GetModels().Select(m => m.DisplayName).ToArray();
            this.toolStripComboBox_ggufModels.Items.Clear();
            this.toolStripComboBox_ggufModels.Items.AddRange(models);
            int index = previous == null ? -1 : Array.FindIndex(models, m => string.Equals(m, previous, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 || models.Length > 0)
            {
                this.toolStripComboBox_ggufModels.SelectedIndex = index >= 0 ? index : 0;
                if (index >= 0)
                {
                    if (hadMmproj) this.toolStripMenuItem_loadMmproj.Checked = this.toolStripMenuItem_loadMmproj.Enabled && mmprojChecked;
                    if (hadDraft) this.toolStripMenuItem_specDraft.Checked = this.toolStripMenuItem_specDraft.Enabled && draftChecked;
                }
            }
            else
            {
                this.toolStripMenuItem_loadMmproj.Enabled = false;
                this.toolStripMenuItem_loadMmproj.Checked = false;
                this.toolStripMenuItem_loadMmproj.Text = "No MMProj available.";
                this.toolStripMenuItem_specDraft.Enabled = false;
                this.toolStripMenuItem_specDraft.Checked = false;
                this.toolStripMenuItem_specDraft.Text = "No Spec-Draft (MTP/dspark) available.";
            }
        }

        private void toolStripComboBox_ggufModels_SelectedIndexChanged(object sender, EventArgs e)
        {
            string? selectedModel = this.toolStripComboBox_ggufModels.SelectedItem as string;
            if (selectedModel == null)
            {
                return;
            }

            var model = LlamaCppModelLoader.GetModel(selectedModel);
            string? mmprojPath = model?.MmprojFilePath;
            this.toolStripMenuItem_loadMmproj.Enabled = mmprojPath != null;
            if (!this.toolStripMenuItem_loadMmproj.Enabled || mmprojPath == null)
            {
                this.toolStripMenuItem_loadMmproj.Text = "No MMProj available.";
                this.toolStripMenuItem_loadMmproj.Checked = false;
            }
            else
            {
                float mmprojSizeMb = new FileInfo(mmprojPath).Length / 1_048_576f;
                this.toolStripMenuItem_loadMmproj.Text = $"Try load MMProj (+ {mmprojSizeMb:F2} MB)";
                this.toolStripMenuItem_loadMmproj.Checked = this._persistentSettings.LoadMmproj;
            }

            // Spec-draft (MTP / dspark) sub dir detection
            string specLabel = "No Spec-Draft (MTP/dspark) available.";
            bool specAvailable = model?.DraftModelFilePath != null;
            if (specAvailable)
            {
                string kind = model!.DraftSpecType == "draft-dspark" ? "dspark" : "MTP";
                float specSizeMb = new FileInfo(model.DraftModelFilePath!).Length / 1_048_576f;
                specLabel = $"Try load Spec-Draft ({kind}) (+ {specSizeMb:F2} MB)";
            }
            this.toolStripMenuItem_specDraft.Enabled = specAvailable;
            this.toolStripMenuItem_specDraft.Text = specLabel;
            if (!specAvailable)
            {
                this.toolStripMenuItem_specDraft.Checked = false;
            }
            else
            {
                this.toolStripMenuItem_specDraft.Checked = this._persistentSettings.LoadSpecDraft;
            }
        }

        private void toolStripTextBox_temperature_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_temperature.Text.Trim();
            if (float.TryParse(entered, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float temperature) && temperature >= 0)
            {
                this.toolStripTextBox_temperature.Text = temperature.ToString(System.Globalization.CultureInfo.InvariantCulture);
                LlamaOllamaBridge.UserDefinedTemperature = (double) temperature;
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid positive number for temperature.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_temperature.Text = "0.75";
            }

            // Save persistant settings
            this._persistentSettings.Temperature = temperature;
            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_repetationPenalty_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_repetationPenalty.Text.Trim();
            if (float.TryParse(entered, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float penalty) && penalty > 0)
            {
                this.toolStripTextBox_repetationPenalty.Text = penalty.ToString(System.Globalization.CultureInfo.InvariantCulture);
                LlamaOllamaBridge.UserDefinedRepetitionPenalty = (double) penalty;
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid positive number for repetition penalty.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_repetationPenalty.Text = "1.1";
            }

            // Save persistant settings
            this._persistentSettings.RepetitionPenalty = penalty;
            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_presencePenalty_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }
            string entered = this.toolStripTextBox_presencePenalty.Text.Trim();
            if (float.TryParse(entered, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float penalty) && penalty >= 0)
            {
                this.toolStripTextBox_presencePenalty.Text = penalty.ToString(System.Globalization.CultureInfo.InvariantCulture);
                LlamaOllamaBridge.UserDefinedPresencePenalty = (double) penalty;
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid positive number for presence penalty.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_presencePenalty.Text = "0.0";
            }
            // Save persistant settings
            this._persistentSettings.PresencePenalty = penalty;
            this.SavePersistentSettings();
            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripComboBox_reasoningEffort_SelectedIndexChanged(object sender, EventArgs e)
        {
            string? selectedEffort = this.toolStripComboBox_reasoningEffort.SelectedItem as string;
            if (selectedEffort == null)
            {
                return;
            }
            switch (selectedEffort.ToLowerInvariant())
            {
                case "low":
                    LlamaOllamaBridge.UserDefinedReasoningEffort = "low";
                    break;
                case "medium":
                    LlamaOllamaBridge.UserDefinedReasoningEffort = "medium";
                    break;
                case "high":
                    LlamaOllamaBridge.UserDefinedReasoningEffort = "xhigh";
                    break;
                default:
                    LlamaOllamaBridge.UserDefinedReasoningEffort = "xhigh";
                    break;
            }
            // Save persistant settings
            this._persistentSettings.ReasoningEffort = LlamaOllamaBridge.UserDefinedReasoningEffort;
            this.SavePersistentSettings();
        }

        private void toolStripTextBox_contextSize_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_contextSize.Text.Trim();
            if (int.TryParse(entered, out int contextSize) && contextSize > 0)
            {
                this.toolStripTextBox_contextSize.Text = contextSize.ToString();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid positive integer for context size.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_contextSize.Text = "16384";
            }

            // Save persistant settings
            this._persistentSettings.ContextSize = contextSize;
            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_batchSize_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_batchSize.Text.Trim();
            if (int.TryParse(entered, out int batchSize) && batchSize > 0)
            {
                this.toolStripTextBox_batchSize.Text = batchSize.ToString();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid positive integer for batch size.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_batchSize.Text = "1024";
            }

            // Save persistant settings
            this._persistentSettings.BatchSize = batchSize;
            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_tensorSplit_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_tensorSplit.Text.Trim();
            if (entered == "")
            {
                e.SuppressKeyPress = true;
                e.Handled = true;
                return;
            }
            else
            {
                // Validate wheter the entered config is in correct format (x,y,z,...) and all values are positive integers and not more integers than GPUs available
                string[] parts = entered.Split(',');
                if (parts.Length > GpuStats.GpuNames.Count)
                {
                    _ = MessageBox.Show(this, $"Please enter a valid tensor split configuration with at most {GpuStats.GpuNames.Count} values (for {GpuStats.GpuNames.Count} GPUs).", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    this.toolStripTextBox_tensorSplit.Text = "";
                }
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_gpuLayersCount_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_gpuLayersCount.Text.Trim();
            if (int.TryParse(entered, out int gpuLayerCount) && gpuLayerCount >= 0)
            {
                this.toolStripTextBox_gpuLayersCount.Text = gpuLayerCount.ToString();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid non-negative integer for GPU layers count.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_gpuLayersCount.Text = "0";
            }

            // Save persistant settings
            this._persistentSettings.GpuLayersCount = gpuLayerCount;
            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_numberParallelSlots_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_numberParallelSlots.Text.Trim();
            if (int.TryParse(entered, out int parallelSlots) && parallelSlots > 0)
            {
                this.toolStripTextBox_numberParallelSlots.Text = parallelSlots.ToString();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid positive integer for number of parallel slots.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_numberParallelSlots.Text = "1";
            }

            // Save persistant settings
            this._persistentSettings.NumberParallelSlots = parallelSlots;
            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_reasoningBudget_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_reasoningBudget.Text.Trim();
            if (int.TryParse(entered, out int reasoningBudget) && reasoningBudget >= 0)
            {
                this.toolStripTextBox_reasoningBudget.Text = reasoningBudget.ToString();
                LlamaOllamaBridge.UserDefinedReasoningBudget = reasoningBudget;
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid non-negative integer for reasoning budget (tokens).", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_reasoningBudget.Text = "0";
            }

            // Save persistant settings
            this._persistentSettings.ReasoningBudget = reasoningBudget;
            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_specDraftNMax_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_specDraftNMax.Text.Trim();
            if (int.TryParse(entered, out int specDraftNMax) && specDraftNMax > 0)
            {
                this.toolStripTextBox_specDraftNMax.Text = specDraftNMax.ToString();
                this._persistentSettings.SpecDraftNMax = specDraftNMax;
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid positive integer for spec-draft n-max.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_specDraftNMax.Text = this._persistentSettings.SpecDraftNMax.ToString();
            }

            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_specDraftPMin_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_specDraftPMin.Text.Trim();
            if (float.TryParse(entered, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float specDraftPMin) && specDraftPMin >= 0 && specDraftPMin <= 1)
            {
                this.toolStripTextBox_specDraftPMin.Text = specDraftPMin.ToString(System.Globalization.CultureInfo.InvariantCulture);
                this._persistentSettings.SpecDraftPMin = specDraftPMin;
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid number between 0 and 1 for spec-draft p-min.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_specDraftPMin.Text = this._persistentSettings.SpecDraftPMin.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_topP_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_topP.Text.Trim();
            if (float.TryParse(entered, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float topP) && topP > 0 && topP <= 1)
            {
                this.toolStripTextBox_topP.Text = topP.ToString(System.Globalization.CultureInfo.InvariantCulture);
                LlamaOllamaBridge.UserDefinedTopP = (double) topP;
                this._persistentSettings.UserTopP = topP;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid number between 0 and 1 for top-p.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_topP.Text = "0.9";
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_minP_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_minP.Text.Trim();
            if (float.TryParse(entered, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float minP) && minP >= 0 && minP < 1)
            {
                this.toolStripTextBox_minP.Text = minP.ToString(System.Globalization.CultureInfo.InvariantCulture);
                LlamaOllamaBridge.UserDefinedMinP = (double) minP;
                this._persistentSettings.UserMinP = minP;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid number between 0 and 1 for min-p.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_minP.Text = "0.0";
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_topK_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_topK.Text.Trim();
            if (int.TryParse(entered, out int topK) && topK >= 0)
            {
                this.toolStripTextBox_topK.Text = topK.ToString();
                LlamaOllamaBridge.UserDefinedTopK = topK;
                this._persistentSettings.UserTopK = topK;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid non-negative integer for top-k.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_topK.Text = "40";
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void showUsageToolStripMenuItem_CheckedChanged(object sender, EventArgs e)
        {
            this.toolStripTextBox_percentageColor.Enabled = this.showUsageToolStripMenuItem.Checked;
            this._persistentSettings.ShowPerCorePercent = this.showUsageToolStripMenuItem.Checked;
            this.SavePersistentSettings();
        }

        private void showTokenssToolStripMenuItem_CheckedChanged(object sender, EventArgs e)
        {
            this._persistentSettings.ShowTokensPerSecond = this.showTokenssToolStripMenuItem.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_trimThinkingBlocks_CheckedChanged(object sender, EventArgs e)
        {
            LlamaOllamaBridge.Enabled = this.toolStripMenuItem_trimThinkingBlocks.Checked;
            this._persistentSettings.TrimThinkingBlocks = LlamaOllamaBridge.Enabled;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_configTrimToolResults_CheckedChanged(object sender, EventArgs e)
        {
            LlamaOllamaBridge.TrimToolResults = this.toolStripMenuItem_configTrimToolResults.Checked;
            this._persistentSettings.TrimThinkingToolResults = LlamaOllamaBridge.TrimToolResults;
            this.SavePersistentSettings();
        }

        private void toolStripTextBox_configKeepLastMessages_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_configKeepLastMessages.Text.Trim();
            if (int.TryParse(entered, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int keepLastMessages))
            {
                this.toolStripTextBox_configKeepLastMessages.Text = keepLastMessages.ToString(System.Globalization.CultureInfo.InvariantCulture);
                LlamaOllamaBridge.KeepLastMessages = keepLastMessages;
                this._persistentSettings.TrimThinkingKeepLastMessages = keepLastMessages;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Enter a non-negative whole number for the number of recent messages to keep unchanged.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_configKeepLastMessages.Text = LlamaOllamaBridge.KeepLastMessages.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripMenuItem_onlyKeepToolCallSkeletons_CheckedChanged(object sender, EventArgs e)
        {
            string mode = this.toolStripMenuItem_onlyKeepToolCallSkeletons.Checked ? "Skeleton" : "Keep";
            LlamaOllamaBridge.ToolCallMode = mode;
            this._persistentSettings.TrimThinkingToolCallMode = mode;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_logGenerationSpeed_CheckedChanged(object sender, EventArgs e)
        {
            this._persistentSettings.DebugConsoleLogGenerationSpeed = this.toolStripMenuItem_logGenerationSpeed.Checked;
            this.SavePersistentSettings();
        }

        private void smartPromptOptimizationsToolStripMenuItem_CheckedChanged(object sender, EventArgs e)
        {
            SmartPromptOptimizationSettings.IsEnabled = this.smartPromptOptimizationsToolStripMenuItem.Checked;
            this._persistentSettings.SmartPromptEnabled = SmartPromptOptimizationSettings.IsEnabled;
            this.SavePersistentSettings();
        }

        private void toolStripTextBox_promptSafetyRatio_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_promptSafetyRatio.Text.Trim();
            if (double.TryParse(entered, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double value) && value > 0.1 && value <= 1.0)
            {
                SmartPromptOptimizationSettings.PromptSafetyRatio = value;
                this.toolStripTextBox_promptSafetyRatio.Text = value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                this._persistentSettings.SmartPromptSafetyRatio = value;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid number between 0.10 and 1.00 for prompt safety ratio.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_promptSafetyRatio.Text = SmartPromptOptimizationSettings.PromptSafetyRatio.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_smartBudgetRatio_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_smartBudgetRatio.Text.Trim();
            if (double.TryParse(entered, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double value) && value > 0.1 && value <= 1.0)
            {
                SmartPromptOptimizationSettings.SmartBudgetRatio = value;
                this.toolStripTextBox_smartBudgetRatio.Text = value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                this._persistentSettings.SmartPromptBudgetRatio = value;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid number between 0.10 and 1.00 for smart budget ratio.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_smartBudgetRatio.Text = SmartPromptOptimizationSettings.SmartBudgetRatio.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_largeMessageThresholdChars_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_largeMessageThresholdChars.Text.Trim();
            if (int.TryParse(entered, out int value) && value >= 256)
            {
                SmartPromptOptimizationSettings.LargeMessageThresholdChars = value;
                this.toolStripTextBox_largeMessageThresholdChars.Text = value.ToString();
                this._persistentSettings.SmartPromptLargeMessageThresholdChars = value;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid integer >= 256 for large message threshold chars.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_largeMessageThresholdChars.Text = SmartPromptOptimizationSettings.LargeMessageThresholdChars.ToString();
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_skeletonMaxLines_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_skeletonMaxLines.Text.Trim();
            if (int.TryParse(entered, out int value) && value >= 5)
            {
                SmartPromptOptimizationSettings.SkeletonMaxLines = value;
                this.toolStripTextBox_skeletonMaxLines.Text = value.ToString();
                this._persistentSettings.SmartPromptSkeletonMaxLines = value;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid integer >= 5 for skeleton max lines.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_skeletonMaxLines.Text = SmartPromptOptimizationSettings.SkeletonMaxLines.ToString();
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_focusKeywordLimit_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_focusKeywordLimit.Text.Trim();
            if (int.TryParse(entered, out int value) && value >= 1)
            {
                SmartPromptOptimizationSettings.FocusKeywordLimit = value;
                this.toolStripTextBox_focusKeywordLimit.Text = value.ToString();
                this._persistentSettings.SmartPromptFocusKeywordLimit = value;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid integer >= 1 for focus keyword limit.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_focusKeywordLimit.Text = SmartPromptOptimizationSettings.FocusKeywordLimit.ToString();
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_tailKeepBonusChars_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_tailKeepBonusChars.Text.Trim();
            if (int.TryParse(entered, out int value) && value >= 0)
            {
                SmartPromptOptimizationSettings.TailKeepBonusChars = value;
                this.toolStripTextBox_tailKeepBonusChars.Text = value.ToString();
                this._persistentSettings.SmartPromptTailKeepBonusChars = value;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid integer >= 0 for tail keep bonus chars.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_tailKeepBonusChars.Text = SmartPromptOptimizationSettings.TailKeepBonusChars.ToString();
            }

            e.SuppressKeyPress = true;
            e.Handled = true;
        }


        private void toolStripMenuItem_thinking_CheckedChanged(object sender, EventArgs e)
        {
            this._persistentSettings.Thinking = this.toolStripMenuItem_thinking.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripTextBox_percentageColor_TextChanged(object sender, EventArgs e)
        {
            string hex = this.toolStripTextBox_percentageColor.Text.Replace("#", "");
            if (hex.Length == 6 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int rgb))
            {
                // rgb is RRGGBB; construct an opaque Color (add alpha byte)
                this._percentageColor = Color.FromArgb(unchecked((int) 0xFF000000 | rgb));
            }
            else
            {
                this._percentageColor = null;
            }

            this._persistentSettings.PerCorePercentColor = ("#" + hex.Replace("#", "")).ToUpperInvariant();
            this.SavePersistentSettings();
        }

        private void KVoffload_ToolStripMenuItem_CheckedChanged(object sender, EventArgs e)
        {
            this._persistentSettings.KvOffload = this.KVoffload_ToolStripMenuItem.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripComboBox_cacheType_SelectedIndexChanged(object sender, EventArgs e)
        {
            this._persistentSettings.KvCacheType = this.toolStripComboBox_cacheType.Text;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_toolCalls_CheckedChanged(object sender, EventArgs e)
        {
            this._persistentSettings.LlamaServerToolCalling = this.toolStripMenuItem_toolCalls.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_noWarmup_CheckedChanged(object sender, EventArgs e)
        {
            this._persistentSettings.NoWarmup = this.toolStripMenuItem_noWarmup.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_fitMode_CheckedChanged(object sender, EventArgs e)
        {
            this._persistentSettings.FitMode = this.toolStripMenuItem_fitMode.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_hideCmd_CheckedChanged(object sender, EventArgs e)
        {
            this._persistentSettings.HideCmd = this.toolStripMenuItem_hideCmd.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripTextBox_openAiApiUrl_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }
            string entered = this.toolStripTextBox_openAiApiUrl.Text.Trim();
            if (Uri.TryCreate(entered, UriKind.Absolute, out Uri? apiUrl))
            {
                this._persistentSettings.OpenAIApiUrl = apiUrl.ToString();
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid URL for the OpenAI API.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_openAiApiUrl.Text = string.Empty;
            }
            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_ollamaPort_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }
            string entered = this.toolStripTextBox_ollamaPort.Text.Trim();
            if (int.TryParse(entered, out int port) && port > 0 && port <= 65535)
            {
                this._persistentSettings.OllamaPort = port;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid integer between 1 and 65535 for the Ollama server port.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_ollamaPort.Text = "11434";
            }
            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_llamacppPort_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }
            string entered = this.toolStripTextBox_llamacppPort.Text.Trim();
            if (int.TryParse(entered, out int port) && port > 0 && port <= 65535)
            {
                this._persistentSettings.LlamaCppServerPort = port;
                this.SavePersistentSettings();
            }
            else
            {
                _ = MessageBox.Show(this, "Please enter a valid integer between 1 and 65535 for the llama.cpp server port.", "Invalid Input", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                this.toolStripTextBox_llamacppPort.Text = "8080";
            }
            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void toolStripTextBox_additionalArgs_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            // With regex count args
            string entered = this.toolStripTextBox_additionalArgs.Text.Trim();
            Regex argSplitRegex = LoadArgsRegex();
            MatchCollection matches = argSplitRegex.Matches(entered);
            this.toolStripMenuItem_additionalArgs.Text = $"Additional Load Args ({matches.Count})";

            this._persistentSettings.AdditionalLoadArgs = this.toolStripTextBox_additionalArgs.Text;
            this.SavePersistentSettings();
        }

        private void printGenerationStatsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            bool isChecked = this.printGenerationStatsToolStripMenuItem.Checked;

            LlamaOllamaBridge.GetGenerationStatsText = isChecked;

            // Apply to persistent settings
            this._persistentSettings.PrintGenerationStats = isChecked;
            this.SavePersistentSettings();
        }

        private void toolStripTextBox_injectToolCallingRules_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_injectToolCallingRules.Text.Trim();
            SmartPromptOptimizationSettings.StrictToolCallingRulesInjectionPrompt = entered;

            this._persistentSettings.StrictToolCallingRulesInjectionPrompt = entered;
            this.SavePersistentSettings();

            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void injectToolCallingRulesToolStripMenuItem_CheckedChanged(object sender, EventArgs e)
        {
            SmartPromptOptimizationSettings.InjectStrictToolCallingRules = this.injectToolCallingRulesToolStripMenuItem.Checked;
            this._persistentSettings.InjectStrictToolCallingRules = SmartPromptOptimizationSettings.InjectStrictToolCallingRules;
            this.SavePersistentSettings();
        }

        private void extendCopilotSystemPromptToolStripMenuItem_CheckedChanged(object sender, EventArgs e)
        {
            bool isChecked = this.extendCopilotSystemPromptToolStripMenuItem.Checked;
            string entered = this.toolStripTextBox_additionalCopilotSystemPrompt.Text.Trim();

            this._persistentSettings.ExtendCopilotSystemPrompt = isChecked;
            this._persistentSettings.AdditionalCopilotSystemPrompt = entered;
            LlamaOllamaBridge.AdditionalCopilotSystemPrompt = isChecked ? this._persistentSettings.AdditionalCopilotSystemPrompt : string.Empty;

            this.SavePersistentSettings();
        }

        private void toolStripTextBox_additionalCopilotSystemPrompt_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            string entered = this.toolStripTextBox_additionalCopilotSystemPrompt.Text.Trim();
            bool isChecked = this.extendCopilotSystemPromptToolStripMenuItem.Checked;

            this._persistentSettings.AdditionalCopilotSystemPrompt = entered;
            this._persistentSettings.ExtendCopilotSystemPrompt = isChecked;
            LlamaOllamaBridge.AdditionalCopilotSystemPrompt = isChecked ? entered : null;

            this.SavePersistentSettings();
            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        [GeneratedRegex(@"--?[a-zA-Z][\w-]*(?:\s+(?:"".*?""|'.*?'|(?!--?[a-zA-Z])[^\s]+))*")]
        private static partial Regex LoadArgsRegex();


        private void toolStripMenuItem_appendParams_CheckedChanged(object sender, EventArgs e)
        {
            bool isChecked = this.toolStripMenuItem_appendParams.Checked;

            LlamaOllamaBridge.AppendParams = isChecked;
            this._persistentSettings.AppendParams = isChecked;
            this.SavePersistentSettings();
        }


    }


}
