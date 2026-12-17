import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { AuthService } from '../../core/services/auth.service';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { ToastService } from '../../core/services/toast.service';
import { ConfirmDialogService } from '../../core/services/ui-ux.service';
import { NotificationSettingsDto, SafetyLimitsDto, TeamMemberDto } from '../../core/models/relister.models';

@Component({
  selector: 'app-settings',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <div>
      <div class="page-head">
        <div>
          <h1>Settings &amp; Safety Guardrails</h1>
          <p class="page-head-sub">Configure per-action daily safety caps, emergency workspace kill switch, data export, and account lifecycle.</p>
        </div>
      </div>

      @if (message()) {
        <div class="banner ok">{{ message() }}</div>
      }
      @if (error()) {
        <div class="banner danger">{{ error() }}</div>
      }

      <!-- 1. Emergency Kill Switch & Per-Action Daily Safety Caps -->
      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>Safety Caps &amp; Kill Switch</h2>
          <p>
            Protects your 100k catalog against accidental bulk edits, runaway CSV uploads, or unintended mass delists.
            All operations fail closed when paused or when a daily cap is reached.
          </p>
        </div>

        <div class="polaris-card polaris-card-pad">
          @if (limits(); as lim) {
            <!-- Emergency Workspace Pause Toggle -->
            <div
              class="banner"
              [class.danger]="tenantPause"
              [class.ok]="!tenantPause"
              style="align-items: center; justify-content: space-between; margin-bottom: 18px;"
            >
              <div>
                <strong>{{ tenantPause ? 'Workspace Paused (Kill Switch Active)' : 'Workspace Active' }}</strong><br />
                <span style="font-size: 12px;">
                  {{ tenantPause
                    ? 'All Create, Edit, Relist, Delist, and Bulk actions are blocked until resumed.'
                    : 'Operations are allowed up to your per-action daily safety caps below.' }}
                </span>
              </div>
              <button
                type="button"
                class="btn sm"
                [class.danger]="!tenantPause"
                [class.primary]="tenantPause"
                [disabled]="savingLimits()"
                (click)="togglePause()"
              >
                {{ tenantPause ? 'Resume Operations' : 'Emergency Pause' }}
              </button>
            </div>

            @if (lim.globalPause) {
              <div class="banner warn">
                <strong>Global System Pause Active:</strong> System administration has paused all tenants globally.
              </div>
            }

            <!-- Live Per-Action Usage Meters -->
            <div class="form-grid-2" style="margin-bottom: 18px;">
              <div class="route-meter tnum" style="margin-bottom: 0;">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 650;">
                  <span>Create / Bulk Upload</span>
                  <span>{{ lim.createUsedToday }} / {{ lim.dailyCreateCap }}</span>
                </div>
                <div class="bar-track" style="margin-top: 6px;">
                  <div class="bar-fill" [style.width.%]="pct(lim.createUsedToday, lim.dailyCreateCap)"></div>
                </div>
              </div>

              <div class="route-meter tnum" style="margin-bottom: 0;">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 650;">
                  <span>Edit / Revise</span>
                  <span>{{ lim.reviseUsedToday }} / {{ lim.dailyReviseCap }}</span>
                </div>
                <div class="bar-track" style="margin-top: 6px;">
                  <div class="bar-fill" [style.width.%]="pct(lim.reviseUsedToday, lim.dailyReviseCap)"></div>
                </div>
              </div>

              <div class="route-meter tnum" style="margin-bottom: 0;">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 650;">
                  <span>Relist (Ended &rarr; Active)</span>
                  <span>{{ lim.relistUsedToday }} / {{ lim.dailyRelistCap }}</span>
                </div>
                <div class="bar-track" style="margin-top: 6px;">
                  <div class="bar-fill" [style.width.%]="pct(lim.relistUsedToday, lim.dailyRelistCap)"></div>
                </div>
              </div>

              <div class="route-meter tnum" style="margin-bottom: 0;">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 650;">
                  <span>Delist / End Active</span>
                  <span>{{ lim.delistUsedToday }} / {{ lim.dailyDelistCap }}</span>
                </div>
                <div class="bar-track" style="margin-top: 6px;">
                  <div class="bar-fill" style="background: var(--danger);" [style.width.%]="pct(lim.delistUsedToday, lim.dailyDelistCap)"></div>
                </div>
              </div>
            </div>

            <!-- Editable Cap Inputs -->
            <form (ngSubmit)="saveSafetyLimits()">
              <div class="form-grid-2">
                <div class="field">
                  <label for="capCreate">Daily Create / Bulk Upload Cap</label>
                  <input id="capCreate" type="number" min="1" max="50000" [(ngModel)]="dailyCreateCap" name="capCreate" />
                </div>
                <div class="field">
                  <label for="capRevise">Daily Edit / Revise Cap</label>
                  <input id="capRevise" type="number" min="1" max="100000" [(ngModel)]="dailyReviseCap" name="capRevise" />
                </div>
                <div class="field">
                  <label for="capRelist">Daily Relist Cap</label>
                  <input id="capRelist" type="number" min="1" max="50000" [(ngModel)]="dailyRelistCap" name="capRelist" />
                </div>
                <div class="field">
                  <label for="capDelist">Daily Delist Cap (Store Protection)</label>
                  <input id="capDelist" type="number" min="1" max="50000" [(ngModel)]="dailyDelistCap" name="capDelist" />
                </div>
              </div>

              <div class="form-grid-2">
                <div class="field" style="margin-bottom: 0;">
                  <label for="csvAge">Fail-Closed Stock CSV Max Age (Hours)</label>
                  <input id="csvAge" type="number" min="1" max="720" [(ngModel)]="csvMaxAgeHours" name="csvAge" />
                </div>
                <div class="field" style="margin-bottom: 0;">
                  <label>Active Inventory Policy</label>
                  <div style="padding-top: 7px;">
                    <span class="pill info">{{ lim.inventoryPolicy }}</span>
                  </div>
                </div>
              </div>

              <div style="display: flex; justify-content: flex-end; margin-top: 16px;">
                <button type="submit" class="btn primary" [disabled]="savingLimits()">
                  {{ savingLimits() ? 'Saving Guardrails...' : 'Save Safety Caps' }}
                </button>
              </div>
            </form>
          } @else {
            <div class="muted" style="font-size: 13px;">Loading workspace safety caps...</div>
          }
        </div>
      </div>

      <!-- 2. Team Members (Shared Store Access) -->
      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>Team Members</h2>
          <p>
            Give staff access to the same connected eBay store, synced catalog, daily safety caps, and audit log —
            without creating duplicate workspaces. Each eBay store links to one active workspace at a time.
          </p>
        </div>

        <div class="polaris-card polaris-card-pad">
          <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 12px;">
            <strong style="font-size: 13.5px;">Workspace Users ({{ team().length }})</strong>
            <span class="pill neutral">1 eBay Store · Shared Catalog</span>
          </div>

          <div style="display: flex; flex-direction: column; gap: 8px; margin-bottom: 16px;">
            @for (m of team(); track m.userId) {
              <div class="setup-step" style="padding: 10px 12px; flex-direction: column; align-items: stretch; gap: 8px;">
                <div style="display: flex; justify-content: space-between; align-items: center; gap: 10px; flex-wrap: wrap;">
                  <div>
                    <div style="font-weight: 600; font-size: 13px;">
                      {{ m.email }}
                      @if (m.isCurrentUser) {
                        <span class="pill ok" style="margin-left: 6px;">You</span>
                      }
                    </div>
                    <div class="muted" style="font-size: 11.5px;">
                      Role: <strong>{{ m.role }}</strong> · Joined {{ m.createdAt | date:'mediumDate' }}
                    </div>
                  </div>
                  @if (isOwner() && !m.isCurrentUser) {
                    <div style="display: flex; gap: 6px;">
                      <button
                        type="button"
                        class="btn sm"
                        (click)="startMemberReset(m.userId)"
                      >
                        Reset Password
                      </button>
                      <button
                        type="button"
                        class="btn sm danger"
                        [disabled]="removingUserId() === m.userId"
                        (click)="removeMember(m)"
                      >
                        {{ removingUserId() === m.userId ? 'Removing...' : 'Remove' }}
                      </button>
                    </div>
                  }
                </div>

                @if (resettingMemberId() === m.userId) {
                  <div style="display: flex; gap: 8px; align-items: center; flex-wrap: wrap; border-top: 1px solid var(--border-hairline); padding-top: 8px;">
                    <input
                      type="password"
                      [(ngModel)]="resetMemberPassword"
                      [name]="'reset_' + m.userId"
                      placeholder="New temporary password (min 8 chars)"
                      style="flex: 1; min-width: 200px;"
                    />
                    <button type="button" class="btn sm" (click)="resettingMemberId.set(null); resetMemberPassword = ''">Cancel</button>
                    <button
                      type="button"
                      class="btn sm primary"
                      [disabled]="savingMemberReset() || resetMemberPassword.length < 8"
                      (click)="submitMemberReset(m)"
                    >
                      {{ savingMemberReset() ? 'Saving...' : 'Save Password' }}
                    </button>
                  </div>
                }
              </div>
            }
          </div>

          @if (isOwner()) {
            <form (ngSubmit)="addMember()" style="border-top: 1px solid var(--border-hairline); padding-top: 14px;">
              <div style="font-weight: 650; font-size: 13px; margin-bottom: 10px;">Add Team Member</div>
              <div class="form-grid-2">
                <div class="field">
                  <label for="memberEmail">Teammate email</label>
                  <input id="memberEmail" type="email" [(ngModel)]="newMemberEmail" name="memberEmail" placeholder="lister@yourautoparts.com" required />
                </div>
                <div class="field">
                  <label for="memberPwd">Initial password (min 8 chars)</label>
                  <input id="memberPwd" type="password" [(ngModel)]="newMemberPassword" name="memberPwd" placeholder="Set temporary password" minlength="8" required />
                </div>
              </div>
              <div style="display: flex; justify-content: space-between; align-items: flex-end; gap: 12px; flex-wrap: wrap;">
                <div class="field" style="margin-bottom: 0; min-width: 180px;">
                  <label for="memberRole">Role</label>
                  <select id="memberRole" [(ngModel)]="newMemberRole" name="memberRole">
                    <option value="Operator">Operator (Manage Listings &amp; Bulk CSV)</option>
                    <option value="Owner">Owner (Full Admin &amp; Team Access)</option>
                  </select>
                </div>
                <button type="submit" class="btn accent" [disabled]="addingMember() || !newMemberEmail || newMemberPassword.length < 8">
                  {{ addingMember() ? 'Adding...' : '+ Add Team Member' }}
                </button>
              </div>
            </form>
          } @else {
            <div class="muted" style="font-size: 12px;">
              Only a workspace Owner can add or remove team members.
            </div>
          }
        </div>
      </div>

      <!-- 3. Listing Change Email Alerts -->
      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>Listing Change Email Alerts</h2>
          <p>
            Automatically email you (or your team inbox) whenever a product listing is created, edited (with before/after field diffs), delisted, relisted, or finished in a bulk CSV/Excel job.
          </p>
        </div>

        <div class="polaris-card polaris-card-pad">
          <div style="display: flex; justify-content: space-between; align-items: center; gap: 10px; flex-wrap: wrap; margin-bottom: 14px;">
            <label style="display: flex; align-items: center; gap: 8px; font-weight: 650; font-size: 13.5px; cursor: pointer;">
              <input type="checkbox" [(ngModel)]="enableListingChangeEmails" name="enableListingChangeEmails" />
              Send email updates on product listing changes
            </label>
            <span class="pill" [class.ok]="smtpConfigured()" [class.warn]="!smtpConfigured()">
              {{ smtpConfigured() ? 'SMTP Active' : 'Dev Console Preview (Configure SMTP for Live Mail)' }}
            </span>
          </div>

          <div class="field">
            <label for="notifRecipients">Alert recipient emails <span class="muted" style="font-weight: 400;">(comma-separated; leave blank to email Workspace Owner)</span></label>
            <input
              id="notifRecipients"
              type="text"
              [(ngModel)]="recipientEmails"
              name="recipientEmails"
              placeholder="manager@yourautoparts.com, owner@yourautoparts.com"
            />
          </div>

          <div style="display: grid; grid-template-columns: repeat(auto-fit, minmax(210px, 1fr)); gap: 8px; margin-bottom: 16px; font-size: 13px;">
            <label style="display: flex; align-items: center; gap: 7px; cursor: pointer;">
              <input type="checkbox" [(ngModel)]="notifyOnCreate" name="notifyOnCreate" [disabled]="!enableListingChangeEmails" />
              New Product Listed
            </label>
            <label style="display: flex; align-items: center; gap: 7px; cursor: pointer;">
              <input type="checkbox" [(ngModel)]="notifyOnEdit" name="notifyOnEdit" [disabled]="!enableListingChangeEmails" />
              Listing Edited / Reverted (with diffs)
            </label>
            <label style="display: flex; align-items: center; gap: 7px; cursor: pointer;">
              <input type="checkbox" [(ngModel)]="notifyOnDelist" name="notifyOnDelist" [disabled]="!enableListingChangeEmails" />
              Listing Delisted / Ended
            </label>
            <label style="display: flex; align-items: center; gap: 7px; cursor: pointer;">
              <input type="checkbox" [(ngModel)]="notifyOnRelist" name="notifyOnRelist" [disabled]="!enableListingChangeEmails" />
              Listing Relisted
            </label>
            <label style="display: flex; align-items: center; gap: 7px; cursor: pointer;">
              <input type="checkbox" [(ngModel)]="notifyOnBulkSummary" name="notifyOnBulkSummary" [disabled]="!enableListingChangeEmails" />
              Bulk CSV / Excel Job Summary
            </label>
          </div>

          <div style="display: flex; justify-content: flex-end; gap: 8px; flex-wrap: wrap;">
            <button type="button" class="btn" [disabled]="sendingTestEmail()" (click)="sendTestEmail()">
              {{ sendingTestEmail() ? 'Sending Test...' : 'Send Test Email' }}
            </button>
            <button type="button" class="btn primary" [disabled]="savingNotifications()" (click)="saveNotifications()">
              {{ savingNotifications() ? 'Saving...' : 'Save Alert Preferences' }}
            </button>
          </div>
        </div>
      </div>

      <!-- 4. Account Email & Password -->
      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>Email &amp; Password</h2>
          <p>Update your sign-in email address or password. Both actions require confirming your current password.</p>
        </div>

        <div class="polaris-card polaris-card-pad" style="display: flex; flex-direction: column; gap: 18px;">
          <form (ngSubmit)="submitChangeEmail()">
            <div style="font-weight: 650; font-size: 13px; margin-bottom: 8px;">Change Sign-In Email</div>
            <div class="form-grid-2">
              <div class="field">
                <label for="newEmailInput">New work email</label>
                <input id="newEmailInput" type="email" [(ngModel)]="newAccountEmail" name="newEmailInput" placeholder="new-owner@yourautoparts.com" required />
              </div>
              <div class="field">
                <label for="emailCurPwd">Current password</label>
                <input id="emailCurPwd" type="password" [(ngModel)]="changeEmailPassword" name="emailCurPwd" autocomplete="current-password" required />
              </div>
            </div>
            <div style="display: flex; justify-content: flex-end;">
              <button
                type="submit"
                class="btn"
                [disabled]="changingEmail() || !newAccountEmail || !changeEmailPassword"
              >
                {{ changingEmail() ? 'Updating Email...' : 'Update Sign-In Email' }}
              </button>
            </div>
          </form>

          <form (ngSubmit)="submitChangePassword()" style="border-top: 1px solid var(--border-hairline); padding-top: 16px;">
            <div style="font-weight: 650; font-size: 13px; margin-bottom: 8px;">Change Password</div>
            <div class="form-grid-2">
              <div class="field">
                <label for="curPwd">Current password</label>
                <input id="curPwd" type="password" [(ngModel)]="currentPassword" name="curPwd" autocomplete="current-password" required />
              </div>
              <div class="field">
                <label for="newOwnPwd">New password (min 8 chars)</label>
                <input id="newOwnPwd" type="password" [(ngModel)]="newOwnPassword" name="newOwnPwd" autocomplete="new-password" minlength="8" required />
              </div>
            </div>
            <div style="display: flex; justify-content: flex-end;">
              <button
                type="submit"
                class="btn primary"
                [disabled]="changingPassword() || !currentPassword || newOwnPassword.length < 8"
              >
                {{ changingPassword() ? 'Updating...' : 'Update Password' }}
              </button>
            </div>
          </form>
        </div>
      </div>

      <!-- 5. Session & Tenant -->
      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>Session &amp; Tenant</h2>
          <p>Your tenant scope is enforced server-side from your authenticated JWT claims and SQL Row-Level Security.</p>
        </div>

        <div class="polaris-card polaris-card-pad">
          <dl class="prop-list" style="margin-top: 0;">
            <dt>Workspace</dt><dd>{{ auth.session()?.tenantName || 'Auto Parts Workspace' }}</dd>
            <dt>Email</dt><dd>{{ auth.session()?.email }}</dd>
            <dt>Role</dt><dd><span class="pill info">{{ auth.session()?.role }}</span></dd>
            <dt>Tenant ID</dt><dd class="mono">{{ auth.session()?.tenantId }}</dd>
            <dt>Token Storage</dt><dd>In-memory JWT + httpOnly cookie (no localStorage)</dd>
          </dl>
          @if (!confirmingSignOut()) {
            <button type="button" class="btn" (click)="confirmingSignOut.set(true)">Sign Out</button>
          } @else {
            <div style="display: flex; align-items: center; gap: 8px; flex-wrap: wrap;">
              <span style="font-size: 12.5px; font-weight: 600;">Sign out now?</span>
              <button type="button" class="btn sm" (click)="confirmingSignOut.set(false)">No, Stay</button>
              <button type="button" class="btn sm danger" (click)="auth.logout()">Yes, Sign Out</button>
            </div>
          }
        </div>
      </div>

      <!-- 3. Data Export -->
      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>Data export</h2>
          <p>Download a CSV archive of your synced listings, operations, and original-to-relisted Item ID lineage.</p>
        </div>

        <div class="polaris-card polaris-card-pad">
          <button class="btn" [disabled]="exporting()" (click)="exportCsv()">
            {{ exporting() ? 'Preparing CSV...' : 'Export Workspace Data (CSV)' }}
          </button>
        </div>
      </div>

      <!-- 4. Delete Workspace -->
      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>Delete workspace</h2>
          <p>Revokes eBay credentials, terminates active sessions, and anonymizes account PII. Requires password confirmation.</p>
        </div>

        <div class="polaris-card polaris-card-pad">
          @if (!confirmingDelete()) {
            <button class="btn danger" (click)="confirmingDelete.set(true)">Delete Account...</button>
          } @else {
            <div class="banner warn">
              <div><strong>Confirm permanent workspace deletion</strong> — enter your password to proceed.</div>
            </div>
            <div class="field">
              <label for="delPwd">Current password</label>
              <input id="delPwd" type="password" [(ngModel)]="deletePassword" placeholder="Enter your password" />
            </div>
            <div style="display: flex; gap: 8px;">
              <button class="btn" (click)="confirmingDelete.set(false); deletePassword = ''">Cancel</button>
              <button class="btn danger" [disabled]="deleting() || !deletePassword" (click)="confirmDelete()">
                {{ deleting() ? 'Deleting...' : 'Confirm Delete Account' }}
              </button>
            </div>
          }
        </div>
      </div>
    </div>
  `
})
export class SettingsComponent implements OnInit {
  readonly auth = inject(AuthService);
  private readonly api = inject(RelisterApiService);
  private readonly toast = inject(ToastService);
  private readonly confirm = inject(ConfirmDialogService);

  limits = signal<SafetyLimitsDto | null>(null);
  savingLimits = signal(false);

  team = signal<TeamMemberDto[]>([]);
  addingMember = signal(false);
  removingUserId = signal<string | null>(null);
  newMemberEmail = '';
  newMemberPassword = '';
  newMemberRole: 'Operator' | 'Owner' = 'Operator';
  resettingMemberId = signal<string | null>(null);
  resetMemberPassword = '';
  savingMemberReset = signal(false);

  enableListingChangeEmails = true;
  notifyOnCreate = true;
  notifyOnEdit = true;
  notifyOnDelist = true;
  notifyOnRelist = true;
  notifyOnBulkSummary = true;
  recipientEmails = '';
  smtpConfigured = signal(false);
  savingNotifications = signal(false);
  sendingTestEmail = signal(false);

  newAccountEmail = '';
  changeEmailPassword = '';
  changingEmail = signal(false);

  currentPassword = '';
  newOwnPassword = '';
  changingPassword = signal(false);

  confirmingSignOut = signal(false);

  isOwner(): boolean {
    return (this.auth.session()?.role ?? '').toLowerCase() === 'owner';
  }

  dailyCreateCap = 500;
  dailyReviseCap = 1000;
  dailyRelistCap = 50;
  dailyDelistCap = 100;
  csvMaxAgeHours = 24;
  tenantPause = false;

  exporting = signal(false);
  confirmingDelete = signal(false);
  deleting = signal(false);
  deletePassword = '';
  message = signal<string | null>(null);
  error = signal<string | null>(null);

  async ngOnInit(): Promise<void> {
    await Promise.all([this.loadLimits(), this.loadTeam(), this.loadNotifications()]);
  }

  async loadNotifications(): Promise<void> {
    try {
      const cfg = await firstValueFrom(this.api.getNotificationSettings());
      this.applyNotificationSettings(cfg);
    } catch {
      // Ignore if table not yet migrated
    }
  }

  private applyNotificationSettings(cfg: NotificationSettingsDto): void {
    this.enableListingChangeEmails = cfg.enableListingChangeEmails;
    this.notifyOnCreate = cfg.notifyOnCreate;
    this.notifyOnEdit = cfg.notifyOnEdit;
    this.notifyOnDelist = cfg.notifyOnDelist;
    this.notifyOnRelist = cfg.notifyOnRelist;
    this.notifyOnBulkSummary = cfg.notifyOnBulkSummary;
    this.recipientEmails = cfg.recipientEmails;
    this.smtpConfigured.set(cfg.smtpConfigured);
  }

  async saveNotifications(): Promise<void> {
    this.savingNotifications.set(true);
    this.error.set(null);
    try {
      const updated = await firstValueFrom(this.api.updateNotificationSettings({
        enableListingChangeEmails: this.enableListingChangeEmails,
        notifyOnCreate: this.notifyOnCreate,
        notifyOnEdit: this.notifyOnEdit,
        notifyOnDelist: this.notifyOnDelist,
        notifyOnRelist: this.notifyOnRelist,
        notifyOnBulkSummary: this.notifyOnBulkSummary,
        recipientEmails: this.recipientEmails
      }));
      this.applyNotificationSettings(updated);
      this.toast.show('ok', 'Email alert preferences saved', updated.enableListingChangeEmails
        ? `Alerts will be delivered to ${updated.recipientEmails || 'Workspace Owner'}.`
        : 'Listing change email alerts are paused.');
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to save alert settings.';
      this.error.set(detail);
    } finally {
      this.savingNotifications.set(false);
    }
  }

  async sendTestEmail(): Promise<void> {
    this.sendingTestEmail.set(true);
    this.error.set(null);
    try {
      const res = await firstValueFrom(this.api.sendTestNotification());
      if (res.sent) {
        this.toast.show('ok', res.mode === 'Smtp' ? 'Test email sent' : 'Test email logged (Dev Preview)', res.message);
      } else {
        this.error.set(res.message);
      }
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to send test email.';
      this.error.set(detail);
    } finally {
      this.sendingTestEmail.set(false);
    }
  }

  startMemberReset(userId: string): void {
    this.resettingMemberId.set(userId);
    this.resetMemberPassword = '';
  }

  async submitMemberReset(member: TeamMemberDto): Promise<void> {
    this.savingMemberReset.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(this.api.resetTeamMemberPassword(member.userId, this.resetMemberPassword));
      this.resettingMemberId.set(null);
      this.resetMemberPassword = '';
      this.toast.show('ok', 'Password reset', `Set a new password for ${member.email} and revoked their old sessions.`);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to reset teammate password.';
      this.error.set(detail);
    } finally {
      this.savingMemberReset.set(false);
    }
  }

  async submitChangeEmail(): Promise<void> {
    this.changingEmail.set(true);
    this.error.set(null);
    try {
      const updated = await this.auth.changeEmail(this.newAccountEmail.trim(), this.changeEmailPassword);
      this.newAccountEmail = '';
      this.changeEmailPassword = '';
      await Promise.all([this.loadTeam(), this.loadNotifications()]);
      this.toast.show('ok', 'Sign-in email updated', `You are now signed in as ${updated.email}.`);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to update sign-in email.';
      this.error.set(detail);
    } finally {
      this.changingEmail.set(false);
    }
  }

  async submitChangePassword(): Promise<void> {
    this.changingPassword.set(true);
    this.error.set(null);
    try {
      await this.auth.changePassword(this.currentPassword, this.newOwnPassword);
      this.currentPassword = '';
      this.newOwnPassword = '';
      this.toast.show('ok', 'Password updated', 'Your login password has been changed.');
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to update password.';
      this.error.set(detail);
    } finally {
      this.changingPassword.set(false);
    }
  }

  async loadTeam(): Promise<void> {
    try {
      const list = await firstValueFrom(this.api.getTeamMembers());
      this.team.set(list);
    } catch {
      this.team.set([]);
    }
  }

  async addMember(): Promise<void> {
    this.addingMember.set(true);
    this.error.set(null);
    this.message.set(null);
    try {
      const added = await firstValueFrom(this.api.addTeamMember({
        email: this.newMemberEmail.trim(),
        password: this.newMemberPassword,
        role: this.newMemberRole
      }));
      this.team.update(list => [...list, added]);
      this.newMemberEmail = '';
      this.newMemberPassword = '';
      this.newMemberRole = 'Operator';
      this.toast.show('ok', 'Team member added', `${added.email} (${added.role}) can now sign in to this workspace.`);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to add team member.';
      this.error.set(detail);
      this.toast.show('danger', 'Could not add teammate', detail);
    } finally {
      this.addingMember.set(false);
    }
  }

  async removeMember(member: TeamMemberDto): Promise<void> {
    const ok = await this.confirm.ask({
      title: 'Remove team member?',
      message: `Remove ${member.email} (${member.role}) from this workspace? Their active sessions will be revoked immediately.`,
      confirmLabel: 'Yes, Remove',
      cancelLabel: 'No, Keep',
      danger: true
    });
    if (!ok) return;

    this.removingUserId.set(member.userId);
    this.error.set(null);
    try {
      await firstValueFrom(this.api.removeTeamMember(member.userId));
      this.team.update(list => list.filter(x => x.userId !== member.userId));
      this.toast.show('ok', 'Team member removed', `${member.email} no longer has access.`);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to remove team member.';
      this.error.set(detail);
    } finally {
      this.removingUserId.set(null);
    }
  }

  pct(used: number, cap: number): number {
    if (cap <= 0) return 0;
    return Math.min(100, Math.round((used / cap) * 100));
  }

  async loadLimits(): Promise<void> {
    try {
      const lim = await firstValueFrom(this.api.getSafetyLimits());
      this.applyLimits(lim);
    } catch {
      this.error.set('Unable to load workspace safety caps. Ensure db/004_per_action_safety_caps.sql has been run.');
    }
  }

  private applyLimits(lim: SafetyLimitsDto): void {
    this.limits.set(lim);
    this.dailyCreateCap = lim.dailyCreateCap;
    this.dailyReviseCap = lim.dailyReviseCap;
    this.dailyRelistCap = lim.dailyRelistCap;
    this.dailyDelistCap = lim.dailyDelistCap;
    this.csvMaxAgeHours = lim.csvMaxAgeHours;
    this.tenantPause = lim.tenantPause;
  }

  async togglePause(): Promise<void> {
    this.tenantPause = !this.tenantPause;
    await this.saveSafetyLimits();
  }

  async saveSafetyLimits(): Promise<void> {
    this.savingLimits.set(true);
    this.error.set(null);
    this.message.set(null);
    try {
      const updated = await firstValueFrom(this.api.updateSafetyLimits({
        dailyCreateCap: Number(this.dailyCreateCap),
        dailyReviseCap: Number(this.dailyReviseCap),
        dailyRelistCap: Number(this.dailyRelistCap),
        dailyDelistCap: Number(this.dailyDelistCap),
        csvMaxAgeHours: Number(this.csvMaxAgeHours),
        tenantPause: this.tenantPause
      }));
      this.applyLimits(updated);
      this.toast.show(
        updated.tenantPause ? 'danger' : 'ok',
        updated.tenantPause ? 'Kill switch enabled' : 'Safety caps saved',
        updated.tenantPause
          ? 'All workspace listing operations are now paused.'
          : `Caps: Create ${updated.dailyCreateCap}, Edit ${updated.dailyReviseCap}, Relist ${updated.dailyRelistCap}, Delist ${updated.dailyDelistCap}.`
      );
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to save safety caps.';
      this.error.set(detail);
      this.toast.show('danger', 'Save failed', detail);
    } finally {
      this.savingLimits.set(false);
    }
  }

  async exportCsv(): Promise<void> {
    this.exporting.set(true);
    this.message.set(null);
    this.error.set(null);
    try {
      const blob = await firstValueFrom(this.api.exportAccountCsv());
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = `relister-export-${new Date().toISOString().slice(0, 10)}.csv`;
      link.click();
      URL.revokeObjectURL(url);
      this.message.set('Workspace CSV export downloaded.');
    } catch {
      this.error.set('Failed to export workspace data.');
    } finally {
      this.exporting.set(false);
    }
  }

  async confirmDelete(): Promise<void> {
    this.deleting.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(this.api.deleteAccount(this.deletePassword));
      await this.auth.logout();
    } catch {
      this.error.set('Account deletion failed. Verify your password and try again.');
    } finally {
      this.deleting.set(false);
    }
  }
}
