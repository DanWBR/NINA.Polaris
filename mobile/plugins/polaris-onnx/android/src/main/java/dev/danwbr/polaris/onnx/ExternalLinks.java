package dev.danwbr.polaris.onnx;

import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.net.Uri;
import android.webkit.WebResourceRequest;

import com.getcapacitor.Bridge;

/**
 * Opens in the device's browser whatever would replace the app's own page.
 *
 * The WebView has a single window, so a link with target="_blank" or a
 * window.open() from the Polaris iframe navigates the main frame. The
 * allowNavigation wildcard lets it through, and the site then takes the place
 * of the tab bar and of the script that handles the Back button, which leaves
 * the operator without a way back to Polaris.
 *
 * The main frame only ever shows the bundled shell. Every Polaris instance
 * lives in an iframe, and iframe navigation isn't touched here.
 */
public final class ExternalLinks {
    private ExternalLinks() { }

    /** True when the navigation was handed to another app (or dropped). */
    public static boolean open(Bridge bridge, WebResourceRequest request) {
        if (bridge == null || request == null || !request.isForMainFrame()) return false;
        Uri url = request.getUrl();
        String scheme = url.getScheme();
        if (!"http".equalsIgnoreCase(scheme) && !"https".equalsIgnoreCase(scheme)) return false;
        if (sameOrigin(url, bridge.getLocalUrl()) || sameOrigin(url, bridge.getServerUrl())) return false;
        try {
            Intent view = new Intent(Intent.ACTION_VIEW, url);
            view.addCategory(Intent.CATEGORY_BROWSABLE);
            bridge.getContext().startActivity(view);
        } catch (ActivityNotFoundException e) {
            // The device doesn't have a browser. Losing the app is still worse.
        }
        return true;
    }

    private static boolean sameOrigin(Uri url, String own) {
        if (own == null) return false;
        Uri o = Uri.parse(own);
        return url.getScheme().equalsIgnoreCase(o.getScheme())
            && url.getAuthority() != null && url.getAuthority().equalsIgnoreCase(o.getAuthority());
    }
}
