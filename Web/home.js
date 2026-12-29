// Bouton « Téléchargements » dans l'en-tête de Jellyfin, pour les administrateurs.
(function () {
  'use strict';
  var ID = 'triAutoHomeButton';
  var LABEL = 'Téléchargements';
  var adminFor = null;
  var checking = null;

  function open() {
    window.Dashboard.navigate(window.Dashboard.getPluginUrl('TriAutoDownloads'));
  }

  function create(modern) {
    var button = document.createElement('button');
    button.id = ID;
    button.type = 'button';
    button.title = LABEL;
    button.setAttribute('aria-label', LABEL);
    if (modern) {
      button.style.cssText = 'background:none;border:0;color:inherit;cursor:pointer;padding:12px;font-size:1.5rem;line-height:1;border-radius:50%;display:inline-flex;';
    } else {
      button.className = 'headerButton headerButtonRight paper-icon-button-light';
    }
    var icon = document.createElement('span');
    icon.className = 'material-icons download';
    icon.setAttribute('aria-hidden', 'true');
    button.appendChild(icon);
    button.addEventListener('click', open);
    return button;
  }

  function visible(el) { return el && el.getClientRects().length > 0; }

  function place() {
    var classic = document.querySelector('.skinHeader .headerRight');
    var toolbar = document.querySelector('header.MuiAppBar-root .MuiToolbar-root');
    var parent = visible(classic) ? classic : (visible(toolbar) ? toolbar : null);
    var existing = document.getElementById(ID);
    if (!parent) { return; }
    if (existing) {
      if (existing.parentNode === parent) { return; }
      existing.remove();
    }
    if (parent === classic) {
      parent.insertBefore(create(false), parent.firstChild);
    } else {
      parent.insertBefore(create(true), parent.lastElementChild);
    }
  }

  function check() {
    var api = window.ApiClient;
    var user = api && window.Dashboard && api.getCurrentUserId && api.getCurrentUserId();
    if (!user) {
      adminFor = null;
      var old = document.getElementById(ID);
      if (old) { old.remove(); }
      return;
    }
    if (adminFor === user) { place(); return; }
    if (checking === user) { return; }
    checking = user;
    var old2 = document.getElementById(ID);
    if (old2) { old2.remove(); }
    api.getCurrentUser().then(function (u) {
      if (u && u.Id === user && u.Policy && u.Policy.IsAdministrator) { adminFor = user; checking = null; place(); }
    }).catch(function () { checking = null; });
  }

  // L'interface redessine son en-tête en changeant de page : le bouton est remis si besoin.
  setInterval(check, 1000);
  check();
})();
