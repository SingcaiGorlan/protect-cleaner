package com.singcaigorlan.protectcleaner;

import android.app.Activity;
import android.graphics.Color;
import android.os.Bundle;
import android.view.View;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;

/**
 * ProtectCleaner for Android: WebView wrapper around the release page / PWA
 * (https://singcaigorlan.github.io/protect-cleaner/).
 *
 * Note: the actual cleanup engine (Windows services + kernel driver removal) is Windows-only;
 * this app gives Android users the release page, download links and update feed.
 */
public class MainActivity extends Activity {
    private static final String HOME_URL = "https://singcaigorlan.github.io/protect-cleaner/";
    private WebView webView;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        getWindow().setStatusBarColor(Color.parseColor("#161B23"));
        getWindow().setNavigationBarColor(Color.parseColor("#161B23"));

        webView = new WebView(this);
        webView.setBackgroundColor(Color.parseColor("#161B23"));
        WebSettings s = webView.getSettings();
        s.setJavaScriptEnabled(true);
        s.setDomStorageEnabled(true);
        s.setCacheMode(WebSettings.LOAD_DEFAULT);
        s.setLoadWithOverviewMode(true);
        s.setUseWideViewPort(true);
        webView.setWebChromeClient(new WebChromeClient());
        webView.setWebViewClient(new WebViewClient() {
            @Override
            public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
                return false; // keep navigation inside the WebView (GitHub / release downloads)
            }
        });
        setContentView(webView);
        if (savedInstanceState != null) webView.restoreState(savedInstanceState);
        else webView.loadUrl(HOME_URL);
    }

    @Override
    protected void onSaveInstanceState(Bundle outState) {
        super.onSaveInstanceState(outState);
        if (webView != null) webView.saveState(outState);
    }

    @Override
    public void onBackPressed() {
        if (webView != null && webView.canGoBack()) webView.goBack();
        else super.onBackPressed();
    }
}
