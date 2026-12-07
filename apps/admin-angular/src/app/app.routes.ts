import { Routes } from '@angular/router';
import { adminGuard, guestGuard, staffGuard } from './core/guards';

export const routes: Routes = [
  { path: 'login', title: 'Connexion · Divertiflix', canActivate: [guestGuard], loadComponent: () => import('./pages/login/login').then(m => m.Login) },
  {
    path: '',
    canActivate: [staffGuard],
    canActivateChild: [staffGuard], // rejoué à chaque navigation entre pages : une session devenue étrangère au personnel ne navigue plus
    loadComponent: () => import('./pages/layout/layout').then(m => m.Layout),
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'dashboard' },
      { path: 'dashboard', title: 'Tableau de bord · Divertiflix', loadComponent: () => import('./pages/dashboard/dashboard').then(m => m.Dashboard) },
      { path: 'catalog', title: 'Catalogue · Divertiflix', loadComponent: () => import('./pages/catalog/catalog').then(m => m.Catalog) },
      { path: 'requests', title: 'Demandes · Divertiflix', loadComponent: () => import('./pages/requests/requests').then(m => m.Requests) },
      { path: 'tickets', title: "Billets d'aide · Divertiflix", loadComponent: () => import('./pages/tickets/tickets').then(m => m.Tickets) },
      { path: 'sensors', title: 'Capteurs · Divertiflix', loadComponent: () => import('./pages/sensors/sensors').then(m => m.Sensors) },
      { path: 'users', title: 'Utilisateurs · Divertiflix', canActivate: [adminGuard], loadComponent: () => import('./pages/users/users').then(m => m.Users) },
      { path: 'services', title: 'Services · Divertiflix', canActivate: [adminGuard], loadComponent: () => import('./pages/services/services').then(m => m.Services) },
      { path: 'infrastructure', pathMatch: 'full', redirectTo: 'services' },   // ancien nom de la page
    ],
  },
  { path: '**', redirectTo: '' },
];
