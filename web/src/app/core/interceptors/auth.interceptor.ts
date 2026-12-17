import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { Router } from '@angular/router';
import { catchError, finalize, from, switchMap, throwError } from 'rxjs';
import { AuthService } from '../services/auth.service';
import { LoadingBarService } from '../services/ui-ux.service';

export const authInterceptor: HttpInterceptorFn = (req, next) => {
  const auth = inject(AuthService);
  const router = inject(Router);
  const loadingBar = inject(LoadingBarService);
  const token = auth.accessToken();

  loadingBar.start();

  const cloned = token
    ? req.clone({
        withCredentials: true,
        setHeaders: { Authorization: `Bearer ${token}` }
      })
    : req.clone({ withCredentials: true });

  return next(cloned).pipe(
    catchError((err: HttpErrorResponse) => {
      if (err.status === 401 && !req.url.includes('/auth/')) {
        return from(auth.tryRefresh()).pipe(
          switchMap((refreshed) => {
            const newToken = auth.accessToken();
            if (refreshed && newToken) {
              const retried = req.clone({
                withCredentials: true,
                setHeaders: { Authorization: `Bearer ${newToken}` }
              });
              return next(retried);
            }
            void auth.logout();
            void router.navigateByUrl('/login');
            return throwError(() => err);
          })
        );
      }
      return throwError(() => err);
    }),
    finalize(() => loadingBar.end())
  );
};
