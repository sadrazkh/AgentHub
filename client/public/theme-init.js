// Runs before first paint so an explicit theme choice does not flash. A file, not inline, because of the CSP.
try {
  var t = localStorage.getItem('ah-theme')
  if (t === 'light' || t === 'dark') document.documentElement.dataset.theme = t
} catch (e) { /* storage blocked: follow the system */ }
