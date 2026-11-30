/* The page without a network (0.4.8, BaseAppOptions.OfflinePage): the worker answers a page with it when the server cannot be reached.
 * It puts its texts in the person's language and goes back to the app as soon as the network returns. Static, kept by the worker (SEC-08). */
import { loadPref, applyDom, setDocumentLang } from './i18n.js';

loadPref();
setDocumentLang();
applyDom();
// back as soon as the network is there again; "Erneut versuchen" does the same by hand
addEventListener('online', () => location.replace('/'));
