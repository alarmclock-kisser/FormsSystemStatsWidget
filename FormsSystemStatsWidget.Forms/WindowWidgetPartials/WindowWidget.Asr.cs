using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using FormsSystemStatsWidget.Core;

namespace FormsSystemStatsWidget.Forms
{
    /// <summary>
    /// Audio (ASR) front-end: a second llama-server instance running a small audio model.
    /// The bridge forwards audio payloads of chat requests to this instance for
    /// transcription and pipes the text on to the main text(+vision) model.
    /// Hybrid lifecycle: a server already listening on the ASR port is attached,
    /// otherwise the widget starts and tracks its own process.
    /// </summary>
    public partial class WindowWidget
    {
        private const int DefaultAsrPort = 7023;
        private const int DefaultAsrProxyPort = 9000;
        private const int AsrStartupTimeoutSeconds = 120;
        private const int AsrOutputTailLines = 60;

        private Process? _asrServerProcess;
        private bool _suppressAsrSettingsSave;

        /// <summary>
        /// Ring buffer of the ASR llama-server's stdout/stderr lines. Kept so a
        /// failed startup can show the user the actual llama-server error instead
        /// of failing silently.
        /// </summary>
        private readonly List<string> _asrServerOutputTail = [];

        private ToolStripMenuItem? _menuAsrHost;
        private ToolStripComboBox? _comboAsrModels;
        private ToolStripTextBox? _boxAsrPort;
        private ToolStripTextBox? _boxAsrExtraArgs;
        private ToolStripMenuItem? _menuAsrLoadAttach;
        private ToolStripMenuItem? _menuAsrKill;
        private ToolStripMenuItem? _menuAsrForwarding;

        // OpenAI proxy (pure OpenAI-to-OpenAI gateway with ASR forwarding,
        // no Ollama API translation).
        private AsrProxyServer? _asrProxyServer;
        private ToolStripMenuItem? _menuAsrProxy;
        private ToolStripTextBox? _boxAsrProxyPort;
        private ToolStripTextBox? _boxAsrProxyTargetUrl;
        private ToolStripTextBox? _boxAsrProxyApiKey;
        private ToolStripTextBox? _boxAsrProxySslCert;
        private ToolStripTextBox? _boxAsrProxySslKey;

        // ------------------------------------------------------------------
        // Menu construction (built in code, same pattern as the OnnxGenai submenus)
        // ------------------------------------------------------------------

        private void BuildAsrSubMenu()
        {
            if (this.ContextMenuStrip == null)
            {
                return;
            }

            this._comboAsrModels = new ToolStripComboBox
            {
                Size = new Size(240, 23),
                DropDownStyle = ComboBoxStyle.DropDown,
                ToolTipText = "Audio (ASR) model for the front-end server. Detected from the GGUF folder by name (whisper, omni, ultravox, gemma-4 e2b/e4b/12b, ...). Models with an mmproj file load it automatically."
            };
            this._comboAsrModels.SelectedIndexChanged += this.ComboAsrModels_SelectedIndexChanged;

            var modelMenu = new ToolStripMenuItem("ASR Model ...");
            modelMenu.DropDownItems.Add(this._comboAsrModels);

            this._boxAsrPort = new ToolStripTextBox
            {
                Size = new Size(70, 23),
                Text = DefaultAsrPort.ToString(CultureInfo.InvariantCulture),
                ToolTipText = "Port of the ASR llama-server instance. A server already listening here is attached instead of starting a new one."
            };
            this._boxAsrPort.KeyDown += this.BoxAsrPort_KeyDown;

            var portMenu = new ToolStripMenuItem("ASR Port");
            portMenu.DropDownItems.Add(this._boxAsrPort);

            this._boxAsrExtraArgs = new ToolStripTextBox
            {
                Size = new Size(260, 23),
                ToolTipText = "Raw extra llama-server arguments for the ASR instance. Appended last, so they override the built-in defaults."
            };
            this._boxAsrExtraArgs.KeyDown += this.BoxAsrExtraArgs_KeyDown;

            var extraArgsMenu = new ToolStripMenuItem("ASR Extra Args");
            extraArgsMenu.DropDownItems.Add(this._boxAsrExtraArgs);

            this._menuAsrLoadAttach = new ToolStripMenuItem("Load / Attach ASR Server")
            {
                ToolTipText = "Attaches to an ASR server already listening on the ASR port, otherwise starts a new llama-server instance with the selected ASR model."
            };
            this._menuAsrLoadAttach.Click += this.AsrLoadAttach_Click;

            this._menuAsrKill = new ToolStripMenuItem("Kill ASR Server")
            {
                ToolTipText = "Stops the ASR server process started by the widget. An externally attached server is only detached."
            };
            this._menuAsrKill.Click += this.AsrKill_Click;

            // Keep-open: action items (no CheckOnClick) would otherwise close
            // the context menu on ItemClicked. The generic WireMenuItemsKeepOpen
            // pass (run after BuildAsrSubMenu) already wires the host dropdown's
            // Closing and the checkable forwarding toggle; these two only need
            // the click-side depth bump.
            this._menuAsrLoadAttach.Click += this.CheckableMenuItemClicked_KeepMenuOpen;
            this._menuAsrKill.Click += this.CheckableMenuItemClicked_KeepMenuOpen;

            this._menuAsrForwarding = new ToolStripMenuItem("ASR Audio Forwarding", null, this.AsrForwarding_CheckedChanged)
            {
                CheckOnClick = true,
                ToolTipText = "Transcribe audio payloads of chat requests via the ASR server before forwarding them to the main model. Applied when the Ollama bridge route is enabled."
            };

            // OpenAI proxy: pure OpenAI-to-OpenAI gateway with ASR forwarding,
            // no Ollama API translation. Clients connect to this port instead
            // of the Ollama bridge (11434) when they want the OpenAI wire format.
            this._boxAsrProxyPort = new ToolStripTextBox
            {
                Size = new Size(70, 23),
                Text = DefaultAsrProxyPort.ToString(CultureInfo.InvariantCulture),
                ToolTipText = "Port of the OpenAI-compatible proxy with ASR forwarding. Clients POST /v1/chat/completions here; audio is transcribed, the rest is passed through to the llama-server."
            };
            this._boxAsrProxyPort.KeyDown += this.BoxAsrProxyPort_KeyDown;

            var proxyPortMenu = new ToolStripMenuItem("Proxy Port");
            proxyPortMenu.DropDownItems.Add(this._boxAsrProxyPort);

            // Target of the proxy: the main model server (or any other OpenAI-compatible
            // endpoint). Chat completions are forwarded here 1:1 after ASR replacement.
            this._boxAsrProxyTargetUrl = new ToolStripTextBox
            {
                Size = new Size(260, 23),
                Text = "http://127.0.0.1:9931",
                ToolTipText = "Target OpenAI-compatible endpoint the proxy forwards to after audio transcription (e.g. your main llama-server). Default: http://127.0.0.1:9931"
            };
            this._boxAsrProxyTargetUrl.KeyDown += this.BoxAsrProxyTargetUrl_KeyDown;

            var proxyTargetMenu = new ToolStripMenuItem("Proxy Target URL");
            proxyTargetMenu.DropDownItems.Add(this._boxAsrProxyTargetUrl);

            this._boxAsrProxyApiKey = new ToolStripTextBox
            {
                Size = new Size(260, 23),
                ToolTipText = "Optional API key sent to the target endpoint as 'Authorization: Bearer <key>' when the client request carries none. Stored DPAPI-protected for your Windows user, never as plaintext."
            };
            this._boxAsrProxyApiKey.KeyDown += this.BoxAsrProxyApiKey_KeyDown;

            var proxyKeyMenu = new ToolStripMenuItem("Proxy API Key");
            proxyKeyMenu.DropDownItems.Add(this._boxAsrProxyApiKey);

            // Optional PEM certificate/key pair so the proxy can serve HTTPS (the
            // phone may insist on https for voice uploads). Same files the ASR
            // llama-server uses via --ssl-cert-file/--ssl-key-file.
            this._boxAsrProxySslCert = new ToolStripTextBox
            {
                Size = new Size(260, 23),
                ToolTipText = "Optional path to a PEM certificate (e.g. C:\\Users\\op\\Documents\\Models\\ssl\\cert.pem). When set together with the key, the proxy also serves https://+:<proxy port>/."
            };
            this._boxAsrProxySslCert.KeyDown += this.BoxAsrProxySsl_KeyDown;

            var proxySslCertMenu = new ToolStripMenuItem("Proxy SSL Cert (PEM)");
            proxySslCertMenu.DropDownItems.Add(this._boxAsrProxySslCert);

            this._boxAsrProxySslKey = new ToolStripTextBox
            {
                Size = new Size(260, 23),
                ToolTipText = "Optional path to the PEM private key (e.g. C:\\Users\\op\\Documents\\Models\\ssl\\key.pem). Required for the proxy HTTPS listener."
            };
            this._boxAsrProxySslKey.KeyDown += this.BoxAsrProxySsl_KeyDown;

            var proxySslKeyMenu = new ToolStripMenuItem("Proxy SSL Key (PEM)");
            proxySslKeyMenu.DropDownItems.Add(this._boxAsrProxySslKey);

            this._menuAsrProxy = new ToolStripMenuItem("Start OpenAI Proxy")
            {
                ToolTipText = "Starts a pure OpenAI-to-OpenAI proxy on the proxy port: audio payloads are transcribed via the ASR server, everything else is forwarded 1:1 to the proxy target URL (default http://127.0.0.1:9931). No Ollama API translation."
            };
            this._menuAsrProxy.Click += this.AsrProxyToggle_Click;
            this._menuAsrProxy.Click += this.CheckableMenuItemClicked_KeepMenuOpen;

            this._menuAsrHost = new ToolStripMenuItem("🎙️ Audio (ASR)")
            {
                Name = "toolStripMenuItem_audioAsr",
                ToolTipText = "Audio front-end: second llama-server instance transcribing audio chat requests for the main model."
            };
            this._menuAsrHost.DropDownItems.AddRange(new ToolStripItem[]
            {
                modelMenu,
                portMenu,
                extraArgsMenu,
                this._menuAsrLoadAttach,
                this._menuAsrKill,
                this._menuAsrForwarding,
                proxyPortMenu,
                proxyTargetMenu,
                proxyKeyMenu,
                proxySslCertMenu,
                proxySslKeyMenu,
                this._menuAsrProxy,
            });

            // Place the ASR group right behind the ONNX-Genai entry.
            int insertIndex = this.ContextMenuStrip.Items.IndexOf(this.toolStripMenuItem_loadOnnxGenaiServer);
            if (insertIndex >= 0)
            {
                this.ContextMenuStrip.Items.Insert(insertIndex + 1, this._menuAsrHost);
            }
            else
            {
                this.ContextMenuStrip.Items.Add(this._menuAsrHost);
            }
        }

        private void ApplyAsrPersistentSettings()
        {
            if (this._comboAsrModels == null || this._boxAsrPort == null || this._boxAsrExtraArgs == null || this._menuAsrForwarding == null
                || this._boxAsrProxyTargetUrl == null || this._boxAsrProxyApiKey == null
                || this._boxAsrProxySslCert == null || this._boxAsrProxySslKey == null)
            {
                return;
            }

            this._suppressAsrSettingsSave = true;
            try
            {
                string[] audioModels = LlamaCppModelLoader.GetAudioModels().Select(m => m.DisplayName).ToArray();
                this._comboAsrModels.Items.Clear();
                this._comboAsrModels.Items.AddRange(audioModels);

                int index = Array.FindIndex(audioModels, m => string.Equals(m, this._persistentSettings.AsrModel, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    this._comboAsrModels.SelectedIndex = index;
                }
                else if (audioModels.Length > 0)
                {
                    this._comboAsrModels.SelectedIndex = 0;
                }

                this._boxAsrPort.Text = this._persistentSettings.AsrPort.ToString(CultureInfo.InvariantCulture);
                this._boxAsrExtraArgs.Text = this._persistentSettings.AsrExtraArgs;
                this._menuAsrForwarding.Checked = this._persistentSettings.AsrEnabled;
                this._boxAsrProxyPort!.Text = this._persistentSettings.AsrProxyPort.ToString(CultureInfo.InvariantCulture);
                this._boxAsrProxyTargetUrl!.Text = this._persistentSettings.AsrProxyTargetUrl;
                this._boxAsrProxyApiKey!.Text = ProtectedSecretStore.Unprotect(this._persistentSettings.AsrProxyApiKeyProtected);
                this._boxAsrProxySslCert!.Text = this._persistentSettings.AsrProxySslCertPath;
                this._boxAsrProxySslKey!.Text = this._persistentSettings.AsrProxySslKeyPath;
            }
            finally
            {
                this._suppressAsrSettingsSave = false;
            }
        }

        private void SaveAsrSettings()
        {
            if (this._suppressAsrSettingsSave)
            {
                return;
            }

            this._persistentSettings.AsrModel = this._comboAsrModels?.SelectedItem as string ?? string.Empty;
            this._persistentSettings.AsrPort = this.GetAsrPortFromUi();
            this._persistentSettings.AsrExtraArgs = this._boxAsrExtraArgs?.Text ?? string.Empty;
            this._persistentSettings.AsrEnabled = this._menuAsrForwarding?.Checked == true;
            this._persistentSettings.AsrProxyPort = this.GetAsrProxyPortFromUi();
            this._persistentSettings.AsrProxyTargetUrl = this.GetAsrProxyTargetUrlFromUi();
            this._persistentSettings.AsrProxyApiKeyProtected =
                ProtectedSecretStore.Protect(this._boxAsrProxyApiKey?.Text?.Trim());
            this._persistentSettings.AsrProxySslCertPath = this._boxAsrProxySslCert?.Text?.Trim() ?? string.Empty;
            this._persistentSettings.AsrProxySslKeyPath = this._boxAsrProxySslKey?.Text?.Trim() ?? string.Empty;
            this.SavePersistentSettings();
        }

        private int GetAsrPortFromUi()
        {
            return int.TryParse(this._boxAsrPort?.Text?.Trim(), out int port) && port is > 0 and <= 65535
                ? port
                : DefaultAsrPort;
        }

        // ------------------------------------------------------------------
        // UI event handlers
        // ------------------------------------------------------------------

        private void ComboAsrModels_SelectedIndexChanged(object? sender, EventArgs e) => this.SaveAsrSettings();

        private void BoxAsrExtraArgs_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;
            this.SaveAsrSettings();
        }

        private void BoxAsrPort_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;

            if (!int.TryParse(this._boxAsrPort?.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) || port is <= 0 or > 65535)
            {
                this._boxAsrPort!.Text = this._persistentSettings.AsrPort.ToString(CultureInfo.InvariantCulture);
                return;
            }

            this._boxAsrPort!.Text = port.ToString(CultureInfo.InvariantCulture);
            this.SaveAsrSettings();
        }

        private async void AsrLoadAttach_Click(object? sender, EventArgs e)
        {
            var cur = this.Cursor;
            this.Cursor = Cursors.WaitCursor;
            try
            {
                // Pure attach/start: wires the transcriber to the ASR server only.
                // The Ollama bridge route is deliberately NOT touched here - the
                // user controls it separately (and the OpenAI proxy is the usual
                // way an ASR server is used alongside a main model).
                bool ok = await this.AttachOrStartAsrAsync(confirmWhenStarting: true);
                Logger.Log(ok
                    ? "[Asr] Load/Attach finished: ASR server ready."
                    : "[Asr] Load/Attach finished: no ASR server available.");
            }
            catch (Exception ex)
            {
                Logger.Log($"[Asr] Load/Attach failed: {ex.Message}");
                _ = MessageBox.Show(this, $"ASR server start failed: {Environment.NewLine}{ex.Message}", "ASR Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                this.Cursor = cur;
                // No ContextMenuStrip.Close() here: clicking an ASR sub-item must
                // not collapse the menu (keep-open wiring above).
            }
        }

        private void AsrKill_Click(object? sender, EventArgs e)
        {
            try
            {
                bool hadTrackedProcess = this._asrServerProcess != null;
                this.StopTrackedAsrServerProcess();
                Logger.Log(hadTrackedProcess
                    ? "[Asr] Killed the widget-tracked ASR server process."
                    : "[Asr] No tracked ASR process; an externally attached server stays running (use 'Kill llama-server' for all instances).");
            }
            catch (Exception ex)
            {
                Logger.Log($"[Asr] Kill failed: {ex.Message}");
            }
            // No ContextMenuStrip.Close() here either - keep the menu open.
        }

        private void BoxAsrProxyPort_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;

            if (!int.TryParse(this._boxAsrProxyPort?.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) || port is <= 0 or > 65535)
            {
                this._boxAsrProxyPort!.Text = DefaultAsrProxyPort.ToString(CultureInfo.InvariantCulture);
                return;
            }

            this._boxAsrProxyPort!.Text = port.ToString(CultureInfo.InvariantCulture);

            // Restart the proxy if it is running, so the new port takes effect.
            if (this._asrProxyServer is not null)
            {
                this.RestartAsrProxyServer();
            }
        }

        private void AsrProxyToggle_Click(object? sender, EventArgs e)
        {
            if (this._asrProxyServer is not null)
            {
                this.StopAsrProxyServer();
            }
            else
            {
                this.StartAsrProxyServer();
                if (this._asrProxyServer is { } server)
                {
                    this.NotifyProxyStartErrorIfAny(server);
                }
            }
        }

        private void StartAsrProxyServer()
        {
            int port = this.GetAsrProxyPortFromUi();
            if (port is <= 0 or > 65535)
            {
                Logger.Log($"[AsrProxy] Invalid proxy port '{this._boxAsrProxyPort?.Text}'; using default {DefaultAsrProxyPort}.");
                port = DefaultAsrProxyPort;
            }

            string targetUrl = this.GetAsrProxyTargetUrlFromUi();
            string? apiKey = ProtectedSecretStore.Unprotect(this._persistentSettings.AsrProxyApiKeyProtected);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                // Fall back to the live field value (not saved yet, e.g. typed but Enter pending).
                apiKey = this._boxAsrProxyApiKey?.Text?.Trim();
            }

            // Optional HTTPS: use the PEM cert/key pair when both paths are set and exist.
            string certPath = this._boxAsrProxySslCert?.Text?.Trim() ?? string.Empty;
            string keyPath = this._boxAsrProxySslKey?.Text?.Trim() ?? string.Empty;
            bool useSsl = !string.IsNullOrWhiteSpace(certPath) && !string.IsNullOrWhiteSpace(keyPath)
                && File.Exists(certPath) && File.Exists(keyPath);
            if (!string.IsNullOrWhiteSpace(certPath) && !string.IsNullOrWhiteSpace(keyPath) && !useSsl)
            {
                // Name the exact file that is missing so a typo in one of the two
                // paths is immediately visible in the log (the proxy then serves
                // plain HTTP and https:// clients get a TLS-handshake error).
                string missing = !File.Exists(certPath)
                    ? $"certificate file not found: '{certPath}'"
                    : $"key file not found: '{keyPath}'";
                Logger.LogWarning($"[AsrProxy] SSL not enabled - {missing}. Starting plain HTTP only; https:// clients will fail on this port.");
            }

            try
            {
                this._asrProxyServer = useSsl
                    ? new AsrProxyServer(port, targetUrl, apiKey, certPath, keyPath)
                    : new AsrProxyServer(port, targetUrl, apiKey);
                this._asrProxyServer.Start();
                this._menuAsrProxy!.Text = "Stop OpenAI Proxy";
                string scheme = useSsl ? "https" : "http";
                Logger.Log($"[AsrProxy] OpenAI proxy started on {scheme}://localhost:{port} (target: {targetUrl}).");
            }
            catch (Exception ex)
            {
                Logger.Log($"[AsrProxy] Failed to start: {ex.Message}");
                _ = MessageBox.Show(this, $"OpenAI proxy failed to start:{Environment.NewLine}{ex.Message}", "ASR Proxy", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Waits briefly for the background listen loop to bind its prefix and
        /// reports a binding failure (e.g. the proxy port is already taken by the
        /// ASR server or another process) to the user. Called from the proxy
        /// toggle so the user gets immediate feedback instead of a silent failure.
        /// </summary>
        private async void NotifyProxyStartErrorIfAny(AsrProxyServer server)
        {
            // Give the background task a moment to bind (or fail). 400 ms is
            // plenty for a local HttpListener.Start() which either succeeds or
            // throws immediately.
            for (int i = 0; i < 8 && server.StartError is null && server.IsListening is false; i++)
            {
                await Task.Delay(50);
            }

            if (server.StartError is not null)
            {
                Logger.LogError($"[AsrProxy] Proxy could not bind on http://localhost:{this.GetAsrProxyPortFromUi()} - {server.StartError}");
                _ = MessageBox.Show(
                    this,
                    $"OpenAI proxy could not start on port {this.GetAsrProxyPortFromUi()}:{Environment.NewLine}{server.StartError}{Environment.NewLine}{Environment.NewLine}" +
                    "The port is probably already in use (e.g. by the ASR server). Change the proxy port in the ASR menu and try again.",
                    "ASR Proxy", MessageBoxButtons.OK, MessageBoxIcon.Error);
                this.StopAsrProxyServer();
            }
        }

        private void StopAsrProxyServer()
        {
            try
            {
                this._asrProxyServer?.Dispose();
            }
            catch
            {
            }

            this._asrProxyServer = null;
            this._menuAsrProxy!.Text = "Start OpenAI Proxy";
            Logger.Log("[AsrProxy] OpenAI proxy stopped.");
        }

        private void RestartAsrProxyServer()
        {
            this.StopAsrProxyServer();
            this.StartAsrProxyServer();
        }

        private int GetAsrProxyPortFromUi()
        {
            return int.TryParse(this._boxAsrProxyPort?.Text?.Trim(), out int port) && port is > 0 and <= 65535
                ? port
                : DefaultAsrProxyPort;
        }

        private string GetAsrProxyTargetUrlFromUi()
        {
            string url = this._boxAsrProxyTargetUrl?.Text?.Trim() ?? string.Empty;
            return string.IsNullOrWhiteSpace(url) ? "http://127.0.0.1:9931" : url;
        }

        private void BoxAsrProxyTargetUrl_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;

            string url = this.GetAsrProxyTargetUrlFromUi();
            this._boxAsrProxyTargetUrl!.Text = url;

            // Restart the proxy if it is running, so the new target takes effect.
            if (this._asrProxyServer is not null)
            {
                this.RestartAsrProxyServer();
            }

            this.SaveAsrSettings();
        }

        private void BoxAsrProxyApiKey_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;

            // Restart the proxy if it is running, so the new key takes effect.
            if (this._asrProxyServer is not null)
            {
                this.RestartAsrProxyServer();
            }

            this.SaveAsrSettings();
        }

        private void BoxAsrProxySsl_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            e.Handled = true;
            e.SuppressKeyPress = true;

            // Restart the proxy if it is running, so a changed certificate takes effect.
            if (this._asrProxyServer is not null)
            {
                this.RestartAsrProxyServer();
            }

            this.SaveAsrSettings();
        }

        private async void AsrForwarding_CheckedChanged(object? sender, EventArgs e)
        {
            this.SaveAsrSettings();

            // Apply immediately when the bridge route is already running.
            if (!this.rerouteAPILlamacppOllamaToolStripMenuItem.Checked)
            {
                return;
            }

            if (this._menuAsrForwarding?.Checked == true)
            {
                var cur = this.Cursor;
                this.Cursor = Cursors.WaitCursor;
                try
                {
                    await this.EnableAsrForwardingAsync();
                }
                finally
                {
                    this.Cursor = cur;
                }
            }
            else
            {
                LlamaAsrTranscriber.AsrPort = 0;
                LlamaAsrTranscriber.AsrModelFamily = null;
                Logger.Log("[Asr] Audio forwarding disabled; audio payloads will be stripped as before.");
            }
        }

        // ------------------------------------------------------------------
        // Attach-or-start lifecycle
        // ------------------------------------------------------------------

        /// <summary>
        /// Attaches to an ASR server already listening on the configured port, otherwise
        /// builds the per-model-type load command, starts a tracked llama-server process
        /// and waits until the server answers /health.
        /// </summary>
        private async Task<bool> AttachOrStartAsrAsync(bool confirmWhenStarting)
        {
            int port = this.GetAsrPortFromUi();
            if (this._boxAsrPort != null)
            {
                this._boxAsrPort.Text = port.ToString(CultureInfo.InvariantCulture);
            }

            // Hybrid: attach when something already speaks llama-server on the port
            // (probed on http AND https) ...
            (bool reachable, bool viaHttps) probe = await LlamaAsrTranscriber.ProbeServerAsync(port);
            if (probe.reachable)
            {
                // Found and running: bridge to the existing instance - never start
                // a second llama-server process on a port that is already taken.
                Logger.Log($"[Asr] ASR server already listening on port {port} ({(probe.viaHttps ? "https" : "http")}) - attaching to the existing server, no new llama-server process started.");
                LlamaAsrTranscriber.AsrPort = port;
                LlamaAsrTranscriber.AsrUseHttps = probe.viaHttps;
                LlamaAsrTranscriber.AsrModelFamily = this.DetectAttachedAsrModelFamily();
                return true;
            }

            // ...otherwise start our own instance (plain http).
            LlamaAsrTranscriber.AsrUseHttps = false;
            string? modelId = this._comboAsrModels?.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(modelId))
            {
                Logger.Log("[Asr] No ASR model selected; cannot start the ASR server.");
                if (confirmWhenStarting)
                {
                    _ = MessageBox.Show(this, "No ASR model selected. Pick an audio model in 'Audio (ASR) > ASR Model'.", "ASR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }

                return false;
            }

            string? command = LlamaCppModelLoader.GetAsrModelLoadCommand(modelId, port, this._boxAsrExtraArgs?.Text);
            if (command == null)
            {
                Logger.Log($"[Asr] ASR model '{modelId}' could not be resolved to a load command.");
                if (confirmWhenStarting)
                {
                    _ = MessageBox.Show(this, $"ASR model '{modelId}' could not be resolved.", "ASR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }

                return false;
            }

            if (confirmWhenStarting)
            {
                DialogResult decision = MessageBox.Show(
                    this,
                    command + Environment.NewLine + Environment.NewLine + $"Start ASR server on port {port}?",
                    "Start ASR Server",
                    MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Question);
                if (decision != DialogResult.OK)
                {
                    return false;
                }
            }

            Logger.Log($"[Asr] Starting ASR llama-server on port {port}: {command}");
            this.StartAsrServerProcess(command);

            // llama-server binds the port only after the model is loaded - poll /health.
            for (int elapsed = 0; elapsed < AsrStartupTimeoutSeconds; elapsed++)
            {
                (bool reachable, bool viaHttps) startupProbe = await LlamaAsrTranscriber.ProbeServerAsync(port);
                if (startupProbe.reachable)
                {
                    LlamaAsrTranscriber.AsrPort = port;
                    LlamaAsrTranscriber.AsrUseHttps = startupProbe.viaHttps;
                    LlamaAsrTranscriber.AsrModelFamily = WindowWidget.GetAsrModelFamily(modelId);
                    Logger.Log($"[Asr] ASR server is up on port {port} ({(startupProbe.viaHttps ? "https" : "http")}) after ~{elapsed}s.");
                    return true;
                }

                if (this._asrServerProcess != null && this._asrServerProcess.HasExited)
                {
                    // Surface the real llama-server error (bad flag, missing file,
                    // OOM, ...) instead of failing silently after the wait cursor.
                    int exitCode = -1;
                    try { exitCode = this._asrServerProcess.ExitCode; } catch { }
                    string tail = this.GetAsrServerOutputTailText();
                    Logger.Log($"[Asr] ASR server process exited during startup (exit code {exitCode}).{Environment.NewLine}{tail}");
                    if (confirmWhenStarting)
                    {
                        _ = MessageBox.Show(
                            this,
                            $"The ASR llama-server exited during startup (exit code {exitCode}).{Environment.NewLine}{Environment.NewLine}{tail}",
                            "ASR Server Error",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Error);
                    }

                    return false;
                }

                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            Logger.Log($"[Asr] ASR server did not become reachable on port {port} within {AsrStartupTimeoutSeconds}s.");
            if (confirmWhenStarting)
            {
                _ = MessageBox.Show(
                    this,
                    $"The ASR llama-server did not answer /health on port {port} within {AsrStartupTimeoutSeconds}s.{Environment.NewLine}{Environment.NewLine}" +
                    "Check the log ([Asr] lines) for the server output - common causes: model still loading, wrong port, or unsupported flags.",
                    "ASR Server Timeout",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }

            return false;
        }

        /// <summary>
        /// Called by the bridge enable flow: wires the ASR port into the transcriber
        /// (soft - the bridge stays up even when the ASR server is unavailable).
        /// </summary>
        private async Task EnableAsrForwardingAsync()
        {
            if (this._menuAsrForwarding?.Checked != true)
            {
                LlamaAsrTranscriber.AsrPort = 0;
                LlamaAsrTranscriber.AsrModelFamily = null;
                Logger.Log("[Asr] Bridge enabled with ASR forwarding toggled off - audio payloads will be stripped as before.");
                return;
            }

            bool ok = await this.AttachOrStartAsrAsync(confirmWhenStarting: false);
            if (!ok)
            {
                LlamaAsrTranscriber.AsrPort = 0;
                LlamaAsrTranscriber.AsrModelFamily = null;
                Logger.Log("[Asr] Bridge enabled without a reachable ASR server (soft): text chat keeps working; audio requests will be rejected until an ASR server is up.");
            }
        }

        /// <summary>
        /// Family string for the transcriber, derived from the detected ASR kind of the
        /// selected model. "lfm3" changes routing to the documented media-tag prompt;
        /// "gemma4" makes the chat route send enable_thinking=false plus a max_tokens
        /// cap (Gemma 4 is a thinking model and would otherwise return an empty
        /// transcript); everything else (whisper, omni) uses the generic routes.
        /// </summary>
        internal static string? GetAsrModelFamily(string? modelId)
        {
            var model = LlamaCppModelLoader.GetModel(modelId ?? string.Empty);
            if (model == null)
            {
                return null;
            }

            if (model.AsrKind == AsrModelKind.Lfm3)
            {
                return "lfm3";
            }

            string? rootDir = model.ModelFilePaths.Count > 0
                ? System.IO.Path.GetDirectoryName(model.ModelFilePaths[0])
                : null;
            if (LlamaCppModelLoader.IsGemmaAudioModel(model.Name, rootDir))
            {
                return "gemma4";
            }

            return null;
        }

        /// <summary>
        /// Best-effort family detection for an externally attached server: the model
        /// identity comes from the selected combo entry (the folder scan knows the
        /// same GGUFs whether or not this widget started the server).
        /// </summary>
        private string? DetectAttachedAsrModelFamily() =>
            WindowWidget.GetAsrModelFamily(this._comboAsrModels?.SelectedItem as string);

        private void StartAsrServerProcess(string fullCommand)
        {
            if (string.IsNullOrWhiteSpace(fullCommand))
            {
                throw new InvalidOperationException("ASR llama-server command is empty.");
            }

            this.StopTrackedAsrServerProcess();

            string trimmed = fullCommand.Trim();
            const string executableName = "llama-server";
            string arguments = trimmed.StartsWith(executableName + " ", StringComparison.OrdinalIgnoreCase)
                ? trimmed[(executableName.Length + 1)..]
                : string.Empty;

            // llama-server must be resolvable: prefer PATH, fall back to the image
            // path of an already running llama-server.exe (the widget's own model
            // load uses the same bare name, but a machine may run its servers from
            // a folder that is not on PATH).
            string fileName = executableName;
            this._asrServerProcess = this.TryStartAsrProcess(fileName, arguments);
            if (this._asrServerProcess == null)
            {
                string? fallbackExe = FindRunningLlamaServerExePath();
                if (fallbackExe != null && !string.Equals(fallbackExe, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Log($"[Asr] 'llama-server' not resolvable via PATH - using the image path of a running llama-server.exe: {fallbackExe}");
                    this._asrServerProcess = this.TryStartAsrProcess(fallbackExe, arguments);
                }

                if (this._asrServerProcess == null)
                {
                    throw new InvalidOperationException(
                        "Could not start 'llama-server': it was not found on PATH and no running llama-server.exe " +
                        "instance provided a fallback path. Add the llama.cpp folder to PATH (or start one llama-server " +
                        "instance manually) and try again.");
                }
            }

            this._asrServerProcess.BeginOutputReadLine();
            this._asrServerProcess.BeginErrorReadLine();
            Logger.Log($"[Asr] Started ASR llama-server on port {this.GetAsrPortFromUi()}.");
        }

        /// <summary>
        /// Starts one ASR llama-server process (or null when the executable could not
        /// be resolved/started). Output/error lines are captured into the tail buffer
        /// so a failed startup can report the actual llama-server error to the user.
        /// </summary>
        private Process? TryStartAsrProcess(string fileName, string arguments)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };
            process.OutputDataReceived += this.HandleAsrServerOutputDataReceived;
            process.ErrorDataReceived += this.HandleAsrServerOutputDataReceived;

            try
            {
                if (!process.Start())
                {
                    return null;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[Asr] Failed to start '{fileName}': {ex.Message}");
                return null;
            }

            return process;
        }

        /// <summary>Image path of any running llama-server.exe, or null when none runs.</summary>
        private static string? FindRunningLlamaServerExePath()
        {
            foreach (Process proc in WidgetStatics.GetLlamaServerProcesses())
            {
                try
                {
                    string? path = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path) &&
                        path.EndsWith("llama-server.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        return path;
                    }
                }
                catch
                {
                    // Protected process - skip.
                }
            }

            return null;
        }

        private void HandleAsrServerOutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            string? line = e.Data;
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            lock (this._asrServerOutputTail)
            {
                this._asrServerOutputTail.Add(line);
                while (this._asrServerOutputTail.Count > AsrOutputTailLines)
                {
                    this._asrServerOutputTail.RemoveAt(0);
                }
            }

            if (!this.toolStripMenuItem_hideCmd.Checked)
            {
                Logger.Log($"[Asr] {line}");
            }
        }

        /// <summary>Captured llama-server output tail, for error dialogs after a failed start.</summary>
        private string GetAsrServerOutputTailText()
        {
            lock (this._asrServerOutputTail)
            {
                return string.Join(Environment.NewLine, this._asrServerOutputTail);
            }
        }

        private void StopTrackedAsrServerProcess()
        {
            if (this._asrServerProcess == null)
            {
                return;
            }

            lock (this._asrServerOutputTail)
            {
                this._asrServerOutputTail.Clear();
            }

            try
            {
                this._asrServerProcess.OutputDataReceived -= this.HandleAsrServerOutputDataReceived;
                this._asrServerProcess.ErrorDataReceived -= this.HandleAsrServerOutputDataReceived;
            }
            catch
            {
            }

            try
            {
                if (!this._asrServerProcess.HasExited)
                {
                    this._asrServerProcess.Kill(true);
                }
            }
            catch
            {
            }

            try
            {
                this._asrServerProcess.Dispose();
            }
            catch
            {
            }

            this._asrServerProcess = null;
        }
    }
}
