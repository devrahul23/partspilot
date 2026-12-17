import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { EbayStatusService } from '../../core/services/ebay-status.service';
import { EbayAccountDto } from '../../core/models/relister.models';

@Component({
  selector: 'app-ebay-connection',
  standalone: true,
  imports: [CommonModule, RouterLink],
  template: `
    <div>
      <div class="page-head">
        <div>
          <h1>eBay Account</h1>
          <p class="page-head-sub">Manage your OAuth seller connection and token encryption status.</p>
        </div>
      </div>

      @if (error()) {
        <div class="banner danger">{{ error() }}</div>
      }

      @if (syncBanner()) {
        <div class="banner ok" style="display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 10px; margin-bottom: 14px;">
          <div>
            <strong>{{ syncBanner() }}</strong>
          </div>
          <a class="btn accent sm" routerLink="/overview">Go to Dashboard →</a>
        </div>
      }

      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>Seller OAuth link</h2>
          <p>
            Refresh tokens are envelope-encrypted with AES-256-GCM before storage and never sent back to the browser.
          </p>
        </div>

        <div class="polaris-card polaris-card-pad">
          @if (account(); as acc) {
            @if (acc.status === 'Active') {
              <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 12px;">
                <strong>Connected eBay Seller</strong>
                <span class="pill ok">{{ acc.status }}</span>
              </div>

              <dl class="prop-list">
                <dt>eBay User ID</dt><dd class="mono">{{ acc.ebayUserId }}</dd>
                <dt>Account ID</dt><dd class="mono">{{ acc.ebayAccountId }}</dd>
                <dt>Last Sync</dt><dd>{{ acc.lastSyncAt ? (acc.lastSyncAt | date:'medium') : 'Never' }}</dd>
                <dt>Granted Scopes</dt><dd class="mono" style="font-size: 11px;">{{ acc.scopes }}</dd>
              </dl>

              <div style="display: flex; gap: 8px; flex-wrap: wrap; align-items: center;">
                <button class="btn primary" (click)="bootstrapSeller()" [disabled]="bootstrapping()">
                  {{ bootstrapping() ? 'Setting up Warehouse & Policies...' : 'Setup Sandbox Warehouse & Policies' }}
                </button>
                <a class="btn accent" routerLink="/listings/new">+ Add Product</a>
                <button class="btn danger" (click)="disconnect()">Disconnect eBay Account</button>
              </div>

              @if (bootstrapResult(); as res) {
                <div class="banner" [class.ok]="res.locationReady && !!res.fulfillmentPolicyId" style="margin-top: 12px; font-size: 12.5px;">
                  <strong>{{ res.message }}</strong>
                  <div class="mono" style="margin-top: 4px; font-size: 11px;">
                    Location: {{ res.merchantLocationKey }} ({{ res.locationReady ? 'Ready' : 'Pending' }}) ·
                    Fulfillment: {{ res.fulfillmentPolicyId || 'Missing' }} ·
                    Payment: {{ res.paymentPolicyId || 'Missing' }} ·
                    Return: {{ res.returnPolicyId || 'Missing' }}
                  </div>
                </div>
              }
            } @else {
              <div class="empty-box" style="padding: 24px 12px;">
                <strong>eBay account disconnected ({{ acc.ebayUserId }})</strong>
                <p class="muted" style="margin: 4px 0 16px;">Reconnect your eBay seller account via OAuth to grant fresh scopes and resume syncing.</p>
                <button class="btn accent" (click)="connect()">Connect eBay Account</button>
              </div>
            }
          } @else {
            <div class="empty-box" style="padding: 24px 12px;">
              <strong>No eBay account connected</strong>
              <p class="muted" style="margin: 4px 0 16px;">Connect a seller account via OAuth to start syncing ended listings.</p>
              <button class="btn accent" (click)="connect()">Connect eBay Account</button>
            </div>
          }
        </div>
      </div>
    </div>
  `
})
export class EbayConnectionComponent implements OnInit {
  private readonly api = inject(RelisterApiService);
  private readonly ebayStatus = inject(EbayStatusService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  account = signal<EbayAccountDto | null>(null);
  error = signal<string | null>(null);
  syncBanner = signal<string | null>(null);
  bootstrapping = signal(false);
  bootstrapResult = signal<{
    merchantLocationKey: string;
    locationReady: boolean;
    policiesOptedIn: boolean;
    fulfillmentPolicyId?: string;
    paymentPolicyId?: string;
    returnPolicyId?: string;
    message: string;
  } | null>(null);

  private get callbackUri(): string {
    return `${window.location.origin}/ebay-connection`;
  }

  async ngOnInit(): Promise<void> {
    const code = this.route.snapshot.queryParamMap.get('code');
    const state = this.route.snapshot.queryParamMap.get('state');
    if (code && state) {
      try {
        const connected = await firstValueFrom(
          this.api.completeEbayCallback(code, state, this.callbackUri)
        );
        this.account.set(connected);
        this.ebayStatus.setAccount(connected);
        await this.router.navigate([], { replaceUrl: true, queryParams: {} });

        // Auto-sync existing listings right after OAuth connect for zero-friction onboarding
        this.syncBanner.set(`Connected as ${connected.ebayUserId}! Syncing your existing eBay listings...`);
        try {
          const synced = await firstValueFrom(this.api.syncListings());
          this.syncBanner.set(
            `Connected as ${connected.ebayUserId} and synced ${synced.syncedCount} existing listings from eBay.`
          );
          await this.refresh();
        } catch {
          this.syncBanner.set(
            `Connected as ${connected.ebayUserId}! You can now sync listings or upload your Excel/CSV catalog.`
          );
        }
        return;
      } catch (err: unknown) {
        const detail = (err as { error?: { detail?: string } })?.error?.detail
          ?? 'Failed to complete eBay OAuth connection.';
        this.error.set(detail);
        await this.router.navigate([], { replaceUrl: true, queryParams: {} });
      }
    }

    await this.refresh();
  }

  async refresh(): Promise<void> {
    try {
      const acc = await firstValueFrom(this.api.getEbayAccount());
      this.account.set(acc);
      this.ebayStatus.setAccount(acc);
    } catch {
      this.account.set(null);
      this.ebayStatus.setAccount(null);
    }
  }

  async connect(): Promise<void> {
    const res = await firstValueFrom(this.api.getConnectUrl(this.callbackUri));
    window.location.href = res.authorizationUrl;
  }

  async disconnect(): Promise<void> {
    await firstValueFrom(this.api.disconnectEbay());
    this.bootstrapResult.set(null);
    await this.refresh();
  }

  async bootstrapSeller(): Promise<void> {
    this.error.set(null);
    this.bootstrapping.set(true);
    try {
      const res = await firstValueFrom(this.api.bootstrapEbaySeller());
      this.bootstrapResult.set(res);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail
        ?? 'Failed to bootstrap Sandbox warehouse and business policies.';
      this.error.set(detail);
    } finally {
      this.bootstrapping.set(false);
    }
  }
}
