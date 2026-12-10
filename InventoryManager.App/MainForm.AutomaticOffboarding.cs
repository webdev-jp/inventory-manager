using InventoryManager.Core.Ad;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Security;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private bool _automaticOffboardingRunning;
    private readonly CancellationTokenSource _automaticOffboardingCancellation = new();

    private AutomaticOffboardingPlan? PrepareAutomaticPlan(AutomaticOffboardingPlan? plan, string username)
    {
        if (plan is null) return null;
        AutomaticOffboardingActions.Validate(plan);
        var reason = ProtectedAccountPolicy.Load(_adService, _adService.GetDomainSid()).GetProtectionReason(username);
        if (HoneytokenPolicy.IsHoneytokenUser(username) || reason is not null)
            throw new InvalidOperationException("This account is protected from offboarding: " + (reason ?? username));
        plan.UserSid = _adService.GetUserSid(username) ?? throw new InvalidOperationException("The user's AD identity could not be resolved.");
        if (AutomaticOffboardingActions.All.Any(a => a.Cloud && plan.Steps.Contains(a.Id))) CloudOffboardingSettings.Load().Validate();
        return plan;
    }

    private async Task CheckAutomaticOffboardingAsync()
    {
        if (_automaticOffboardingRunning || IsDisposed || !IsHandleCreated || _automaticOffboardingCancellation.IsCancellationRequested) return;
        _automaticOffboardingRunning = true;
        ScheduledTermination? running = null;
        string? credential = null;
        try
        {
            var candidate = await Task.Run(() =>
            {
                if (_scheduledTerminations.Load().Any(t => t.State == ScheduledTerminationState.Running))
                    _scheduledTerminations.RecoverInterruptedAutomaticRuns(Environment.MachineName, $"{Environment.UserDomainName}\\{Environment.UserName}");
                return _scheduledTerminations.LoadPending().FirstOrDefault(t => t.AutomaticPlan is { } p
                    && t.DueAtUtc <= DateTime.UtcNow
                    && string.Equals(t.ScheduledBy, _suUsername, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.WindowsUser, $"{Environment.UserDomainName}\\{Environment.UserName}", StringComparison.OrdinalIgnoreCase));
            });
            if (IsDisposed || _automaticOffboardingCancellation.IsCancellationRequested) return;
            if (candidate is null) return;
            running = _scheduledTerminations.TryStartAutomatic(candidate.Id, _suUsername, Environment.MachineName,
                $"{Environment.UserDomainName}\\{Environment.UserName}", DateTime.UtcNow);
            if (running is null) return;
            var plan = running.AutomaticPlan!;
            var ad = _adService; // Keep the identity used for preflight stable while the run is active.
            await Task.Run(() =>
            {
                var policy = ProtectedAccountPolicy.Load(ad, ad.GetDomainSid());
                var reason = policy.GetProtectionReason(running.Username);
                if (HoneytokenPolicy.IsHoneytokenUser(running.Username) || reason is not null)
                    throw new InvalidOperationException("Account is protected: " + (reason ?? running.Username));
                if (string.IsNullOrWhiteSpace(plan.UserSid) || !string.Equals(ad.GetUserSid(running.Username), plan.UserSid, StringComparison.Ordinal))
                    throw new InvalidOperationException("The AD account identity changed since scheduling.");
            });
            var signature = ScriptSignatureVerifier.Verify(OffboardingScriptPath, OffboardingScriptSigning.AllowedSignerThumbprints);
            if (!signature.IsValid) throw new InvalidOperationException("Offboarding script signature refused: " + signature.Detail);
            if (!ReferenceEquals(ad, _adService)) throw new InvalidOperationException("AD session identity changed during preflight; review and reschedule.");
            if (_store.Items.Any(i => string.Equals(i.Username.Trim(), running.Username, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(i.EditLockedBy)))
                throw new InvalidOperationException("An inventory record for this user is being edited or offboarded. Review and reschedule.");
            credential = TryExportSuCredentialFile();
            if (ad.Credentials is not null && credential is null)
                throw new InvalidOperationException("Could not hand off the current AD credentials. No fallback identity was used.");
            _audit.Record(SecurityEventType.AutomaticOffboardingStarted, SecuritySeverity.Warning, _suUsername, running.Username,
                $"Plan {running.Id}, run {running.RunId}, ticket {running.Ticket}, actions: {string.Join(", ", plan.Steps)}.");
            Log($"Automatic offboarding started for '{running.Username}', ticket #{running.Ticket}; actions: {string.Join(", ", plan.Steps)}.", AppLogLevel.Warning);
            var result = await AutomaticOffboardingRunner.RunAsync(running, OffboardingScriptPath, credential, _automaticOffboardingCancellation.Token, _appLog.LogDirectory);
            ReportOffboardingTicket(result.ResultPath,running.Username,plan.UserSid);
            _scheduledTerminations.FinishAutomatic(running.Id, running.RunId, _suUsername, DateTime.UtcNow, result.Success, result.Message, result.ResultPath);
            _audit.Record(result.Success ? SecurityEventType.TerminationScheduleCompleted : SecurityEventType.AutomaticOffboardingFailed,
                result.Success ? SecuritySeverity.Info : SecuritySeverity.Warning, _suUsername, running.Username,
                $"Run {running.RunId}: {result.Message} Results: {result.ResultPath}");
            Log($"Automatic offboarding for '{running.Username}': {result.Message} Results: {result.ResultPath}", result.Success ? AppLogLevel.Info : AppLogLevel.Error);
        }
        catch (Exception ex)
        {
            Log("Automatic offboarding requires review: " + ex.Message, AppLogLevel.Error);
            if (running is not null)
            {
                try { _scheduledTerminations.FinishAutomatic(running.Id, running.RunId, _suUsername, DateTime.UtcNow, false, ex.Message, running.ResultPath); }
                catch (Exception saveError) { Log("Could not save offboarding failure; the run remains locked for review: " + saveError.Message, AppLogLevel.Error); }
            }
        }
        finally
        {
            if (credential is not null) { try { File.Delete(credential); } catch { } }
            _automaticOffboardingRunning = false;
        }
    }

    private void ConfigureOffboardingCloud()
    {
        try
        {
            var settings = CloudOffboardingSettings.Load();
            using var dialog = new Form { Text = "Offboarding Cloud Authentication", Size = new Size(630, 410), StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false };
            var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(15) };
            layout.Controls.Add(new Label { Text = "Unattended cloud actions use an Entra application and a certificate in this Windows user's Personal certificate store. The application needs permissions for the actions you select.", Width = 580, Height = 48 });
            TextBox Field(string label, string value)
            {
                layout.Controls.Add(new Label { Text = label, AutoSize = true });
                var box = new TextBox { Width = 565, Text = value }; layout.Controls.Add(box); return box;
            }
            var tenant = Field("Tenant ID", settings.TenantId);
            var client = Field("Application (client) ID", settings.ClientId);
            var org = Field("Organization (tenant.onmicrosoft.com)", settings.Organization);
            var cert = Field("Certificate thumbprint (private key must be available to this Windows user)", settings.CertificateThumbprint);
            var save = new Button { Text = "Save", AutoSize = true };
            save.Click += (_, _) =>
            {
                try
                {
                    new CloudOffboardingSettings { TenantId = tenant.Text.Trim(), ClientId = client.Text.Trim(), Organization = org.Text.Trim(), CertificateThumbprint = cert.Text.Replace(" ", "").Trim() }.Save();
                    dialog.DialogResult = DialogResult.OK; dialog.Close();
                }
                catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "Cloud Settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            layout.Controls.Add(save); dialog.Controls.Add(layout); dialog.ShowDialog(this);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Cloud Settings", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}

