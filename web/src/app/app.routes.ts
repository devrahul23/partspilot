import { Routes } from '@angular/router';
import { authGuard } from './core/guards/auth.guard';
import { unsavedChangesGuard } from './core/guards/unsaved-changes.guard';

export const routes: Routes = [
  {
    path: '',
    pathMatch: 'full',
    title: 'PartsPilot — Used Auto Parts Console',
    loadComponent: () => import('./features/landing/landing.component').then(m => m.LandingComponent)
  },
  {
    path: 'login',
    title: 'Sign In · PartsPilot',
    loadComponent: () => import('./features/auth/login.component').then(m => m.LoginComponent)
  },
  {
    path: 'signup',
    title: 'Create Workspace · PartsPilot',
    data: { mode: 'register' },
    loadComponent: () => import('./features/auth/login.component').then(m => m.LoginComponent)
  },
  {
    path: 'forgot-password',
    title: 'Forgot Password · PartsPilot',
    data: { mode: 'forgot' },
    loadComponent: () => import('./features/auth/login.component').then(m => m.LoginComponent)
  },
  {
    path: 'reset-password',
    title: 'Reset Password · PartsPilot',
    loadComponent: () => import('./features/auth/reset-password.component').then(m => m.ResetPasswordComponent)
  },
  {
    path: 'privacy',
    title: 'Privacy Policy · PartsPilot',
    loadComponent: () => import('./features/legal/legal-pages.component').then(m => m.PrivacyPolicyComponent)
  },
  {
    path: 'terms',
    title: 'Terms of Service · PartsPilot',
    loadComponent: () => import('./features/legal/legal-pages.component').then(m => m.TermsOfServiceComponent)
  },
  {
    path: 'overview',
    title: 'Dashboard · PartsPilot',
    canActivate: [authGuard],
    loadComponent: () => import('./features/overview/overview.component').then(m => m.OverviewComponent)
  },
  {
    path: 'listings/active',
    title: 'Active Listings · PartsPilot',
    canActivate: [authGuard],
    loadComponent: () => import('./features/listings/listings.component').then(m => m.ListingsComponent)
  },
  {
    path: 'listings/ended',
    title: 'Ended Listings · PartsPilot',
    canActivate: [authGuard],
    loadComponent: () => import('./features/candidates/candidates.component').then(m => m.CandidatesComponent)
  },
  {
    path: 'listings/new',
    title: 'Add Product · PartsPilot',
    canActivate: [authGuard],
    canDeactivate: [unsavedChangesGuard],
    loadComponent: () => import('./features/listings/add-listing.component').then(m => m.AddListingComponent)
  },
  { path: 'listings', pathMatch: 'full', redirectTo: 'listings/active' },
  { path: 'candidates', pathMatch: 'full', redirectTo: 'listings/ended' },
  {
    path: 'imports',
    title: 'Bulk CSV / Excel Studio · PartsPilot',
    canActivate: [authGuard],
    loadComponent: () => import('./features/imports/imports.component').then(m => m.ImportsComponent)
  },
  {
    path: 'orders',
    title: 'Orders & Sold Parts · PartsPilot',
    canActivate: [authGuard],
    loadComponent: () => import('./features/orders/orders.component').then(m => m.OrdersComponent)
  },
  {
    path: 'inventory-csv',
    title: 'Inventory Stock · PartsPilot',
    canActivate: [authGuard],
    loadComponent: () => import('./features/inventory-csv/inventory-csv.component').then(m => m.InventoryCsvComponent)
  },
  {
    path: 'operations',
    title: 'Operations & Audit · PartsPilot',
    canActivate: [authGuard],
    loadComponent: () => import('./features/operations/operations.component').then(m => m.OperationsComponent)
  },
  {
    path: 'ebay-connection',
    title: 'eBay Account · PartsPilot',
    canActivate: [authGuard],
    loadComponent: () => import('./features/ebay-connection/ebay-connection.component').then(m => m.EbayConnectionComponent)
  },
  {
    path: 'settings',
    title: 'Settings · PartsPilot',
    canActivate: [authGuard],
    loadComponent: () => import('./features/settings/settings.component').then(m => m.SettingsComponent)
  },
  {
    path: '**',
    title: 'Page Not Found · PartsPilot',
    loadComponent: () => import('./features/legal/not-found.component').then(m => m.NotFoundComponent)
  }
];
