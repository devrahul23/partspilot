import { inject } from '@angular/core';
import { CanDeactivateFn } from '@angular/router';
import { ConfirmDialogService } from '../services/ui-ux.service';

export interface HasUnsavedChanges {
  hasUnsavedChanges(): boolean;
}

export const unsavedChangesGuard: CanDeactivateFn<HasUnsavedChanges> = async (component) => {
  if (!component?.hasUnsavedChanges?.()) {
    return true;
  }

  const confirm = inject(ConfirmDialogService);
  return confirm.ask({
    title: 'Leave without creating listing?',
    message: 'You have unsaved product details on this form. Your draft is saved locally in this browser, or stay to finish publishing.',
    confirmLabel: 'Yes, Leave Page',
    cancelLabel: 'No, Stay Here',
    danger: false
  });
};
