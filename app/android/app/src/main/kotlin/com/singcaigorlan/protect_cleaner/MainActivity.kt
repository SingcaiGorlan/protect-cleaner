package com.singcaigorlan.protect_cleaner

import android.app.AppOpsManager
import android.app.admin.DevicePolicyManager
import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.Settings
import io.flutter.embedding.android.FlutterActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.plugin.common.MethodChannel
import org.json.JSONArray
import org.json.JSONObject
import java.io.File

/**
 * ProtectCleaner Android bridge (MethodChannel: protect_cleaner/platform)
 *
 *  Risk scanning (native Android state, no root):
 *   - enabled accessibility services
 *   - active device administrators
 *   - apps holding SYSTEM_ALERT_WINDOW (overlay)
 *   - apps allowed to install unknown apps
 *   - user apps matching known vendor / bloatware keywords
 *  Remediation opens the relevant system settings screen for the app/permission.
 *
 *  Junk scanning:
 *   - own cache dirs always
 *   - with MANAGE_EXTERNAL_STORAGE ("所有文件访问权限"):
 *       /sdcard/Android/data/<pkg>/cache + code_cache, /sdcard/DCIM/.thumbnails
 */
class MainActivity : FlutterActivity() {
    private val channelName = "protect_cleaner/platform"
    private val familyKeywords = listOf(
        "alibaba", "taobao", "aliyun", "alipay", "aliworkbench", "wangwang", "qianniu",
        "360", "qihoo", "baidu", "kingsoft", "wps", "xunlei", "thunder", "sogou",
        "tencent", "qq", "netease", "mhy", "hoyo"
    )

    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {
        super.configureFlutterEngine(flutterEngine)
        MethodChannel(flutterEngine.dartExecutor.binaryMessenger, channelName)
            .setMethodCallHandler { call, result ->
                try {
                    when (call.method) {
                        "scanRisks" -> result.success(scanRisks())
                        "remediate" -> result.success(remediate(call.argument<String>("id") ?: ""))
                        "junkRoots" -> result.success(junkRoots())
                        "hasAllFilesAccess" -> result.success(hasAllFilesAccess())
                        "requestAllFilesAccess" -> {
                            requestAllFilesAccess()
                            result.success(true)
                        }
                        else -> result.notImplemented()
                    }
                } catch (e: Exception) {
                    result.error("ERR", e.message, null)
                }
            }
    }

    // ------------------------------------------------------------------ risk scan

    private fun appLabel(pm: PackageManager, pkg: String): String {
        return try {
            pm.getApplicationLabel(pm.getApplicationInfo(pkg, 0)).toString()
        } catch (e: Exception) {
            pkg
        }
    }

    @Suppress("DEPRECATION")
    private fun opMode(appOps: AppOpsManager, op: String, uid: Int, pkg: String): Int {
        return if (Build.VERSION.SDK_INT >= 29) {
            appOps.unsafeCheckOpNoThrow(op, uid, pkg)
        } else {
            appOps.checkOpNoThrow(op, uid, pkg)
        }
    }

    private fun addItem(arr: JSONArray, id: String, title: String, category: String, state: String, detail: String, path: String, risk: Int) {
        val o = JSONObject()
        o.put("id", id)
        o.put("title", title)
        o.put("category", category)
        o.put("state", state)
        o.put("detail", detail)
        o.put("path", path)
        o.put("riskLevel", risk)
        arr.put(o)
    }

    private fun scanRisks(): String {
        val arr = JSONArray()
        val pm = packageManager
        val addedKeys = HashSet<String>()

        // 1) Enabled accessibility services (highest risk: screen reading / gesture injection)
        try {
            val enabled = Settings.Secure.getString(contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES) ?: ""
            for (entry in enabled.split(':')) {
                val e = entry.trim()
                if (e.isEmpty()) continue
                val pkg = e.substringBefore('/')
                if (pkg.isEmpty() || !addedKeys.add("accessibility|$pkg")) continue
                addItem(
                    arr, "accessibility|$pkg", appLabel(pm, pkg), "无障碍服务", "已开启",
                    "可读取屏幕内容并模拟点击，存在隐私与误操作风险", pkg, 2
                )
            }
        } catch (_: Exception) {}

        // 2) Active device administrators
        try {
            val dpm = getSystemService(Context.DEVICE_POLICY_SERVICE) as DevicePolicyManager
            val admins = dpm.activeAdmins ?: emptyList()
            for (admin in admins) {
                val pkg = admin.packageName
                if (!addedKeys.add("deviceadmin|$pkg")) continue
                addItem(
                    arr, "deviceadmin|$pkg", appLabel(pm, pkg), "设备管理器", "已激活",
                    "拥有锁屏/清除数据等设备管理权限", pkg, 2
                )
            }
        } catch (_: Exception) {}

        // 3) User apps: overlay / install-unknown-apps / known family keywords
        try {
            val appOps = getSystemService(Context.APP_OPS_SERVICE) as AppOpsManager
            val apps = pm.getInstalledApplications(0)
            for (ai in apps) {
                if ((ai.flags and ApplicationInfo.FLAG_SYSTEM) != 0) continue
                val pkg = ai.packageName
                val label = pm.getApplicationLabel(ai).toString()

                try {
                    if (Build.VERSION.SDK_INT >= 23 &&
                        opMode(appOps, AppOpsManager.OPSTR_SYSTEM_ALERT_WINDOW, ai.uid, pkg) == AppOpsManager.MODE_ALLOWED &&
                        addedKeys.add("overlay|$pkg")
                    ) {
                        addItem(arr, "overlay|$pkg", label, "悬浮窗权限", "已授予",
                            "可在其他应用上层显示内容（悬浮窗/遮挡）", pkg, 1)
                    }
                } catch (_: Exception) {}

                try {
                    if (Build.VERSION.SDK_INT >= 26 &&
                        opMode(appOps, AppOpsManager.OPSTR_REQUEST_INSTALL_PACKAGES, ai.uid, pkg) == AppOpsManager.MODE_ALLOWED &&
                        addedKeys.add("install|$pkg")
                    ) {
                        addItem(arr, "install|$pkg", label, "安装未知应用", "已允许",
                            "可从浏览器/第三方渠道安装 APK", pkg, 1)
                    }
                } catch (_: Exception) {}

                val lower = (pkg + " " + label).lowercase()
                if (familyKeywords.any { lower.contains(it) } && addedKeys.add("app|$pkg")) {
                    addItem(arr, "app|$pkg", label, "已知厂商应用", "已安装",
                        "包名/名称匹配已知常驻或推广类厂商关键字", pkg, 2)
                }
            }
        } catch (_: Exception) {}

        return arr.toString()
    }

    private fun remediate(id: String): String {
        val idx = id.indexOf('|')
        val type = if (idx > 0) id.substring(0, idx) else "app"
        val pkg = if (idx > 0) id.substring(idx + 1) else id
        val intent = when (type) {
            "accessibility" -> Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS)
            "overlay" -> if (Build.VERSION.SDK_INT >= 23)
                Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION, Uri.parse("package:$pkg"))
            else Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$pkg"))
            "install" -> if (Build.VERSION.SDK_INT >= 26)
                Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:$pkg"))
            else Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$pkg"))
            else -> Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$pkg"))
        }
        intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        return try {
            startActivity(intent)
            val where = when (type) {
                "accessibility" -> "无障碍设置页"
                "overlay" -> "悬浮窗权限页"
                "install" -> "安装未知应用权限页"
                else -> "$pkg 的应用详情页"
            }
            "已打开$where，请在其中关闭/停用/卸载，返回后点击“重新扫描”"
        } catch (e: Exception) {
            try {
                val fallback = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$pkg"))
                fallback.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                startActivity(fallback)
                "已打开 $pkg 的应用详情页"
            } catch (e2: Exception) {
                "无法打开系统设置：${e2.message}"
            }
        }
    }

    // ------------------------------------------------------------------ junk roots

    private fun hasAllFilesAccess(): Boolean {
        return if (Build.VERSION.SDK_INT >= 30) {
            try { Environment.isExternalStorageManager() } catch (e: Exception) { false }
        } else true
    }

    private fun requestAllFilesAccess() {
        try {
            if (Build.VERSION.SDK_INT >= 30) {
                val intent = Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION, Uri.parse("package:$packageName"))
                intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                startActivity(intent)
            } else if (Build.VERSION.SDK_INT >= 23) {
                requestPermissions(arrayOf(android.Manifest.permission.WRITE_EXTERNAL_STORAGE, android.Manifest.permission.READ_EXTERNAL_STORAGE), 1001)
            }
        } catch (e: Exception) {
            try {
                val intent = Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION)
                intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                startActivity(intent)
            } catch (_: Exception) {}
        }
    }

    private fun junkRoots(): String {
        val allFiles = hasAllFilesAccess()
        val groups = JSONArray()

        fun addGroup(title: String, desc: String, paths: List<String>) {
            if (paths.isEmpty()) return
            val g = JSONObject()
            g.put("title", title)
            g.put("description", desc)
            g.put("paths", JSONArray(paths))
            groups.put(g)
        }

        // own caches (always accessible)
        val own = ArrayList<String>()
        try { cacheDir?.absolutePath?.let { own.add(it) } } catch (_: Exception) {}
        try { codeCacheDir?.absolutePath?.let { own.add(it) } } catch (_: Exception) {}
        try { externalCacheDir?.absolutePath?.let { own.add(it) } } catch (_: Exception) {}
        addGroup("应用自身缓存", "本应用内部缓存、代码缓存与外部缓存", own.distinct())

        if (allFiles) {
            val ext = Environment.getExternalStorageDirectory()
            // other apps' external cache dirs
            val appCaches = ArrayList<String>()
            try {
                val dataDir = File(ext, "Android/data")
                val children = dataDir.listFiles()
                if (children != null) {
                    for (d in children) {
                        if (!d.isDirectory) continue
                        val c1 = File(d, "cache")
                        if (c1.isDirectory) appCaches.add(c1.absolutePath)
                        val c2 = File(d, "code_cache")
                        if (c2.isDirectory) appCaches.add(c2.absolutePath)
                        if (appCaches.size > 800) break
                    }
                }
            } catch (_: Exception) {}
            addGroup("其他应用外部缓存", "Android/data/<应用>/cache 与 code_cache（可重新生成）", appCaches)

            // thumbnails
            val thumbs = ArrayList<String>()
            try {
                val t1 = File(ext, "DCIM/.thumbnails")
                if (t1.isDirectory) thumbs.add(t1.absolutePath)
                val t2 = File(ext, "Pictures/.thumbnails")
                if (t2.isDirectory) thumbs.add(t2.absolutePath)
            } catch (_: Exception) {}
            addGroup("缩略图缓存", "相册缩略图缓存（.thumbnails）", thumbs)
        }

        val root = JSONObject()
        root.put("allFiles", allFiles)
        root.put("groups", groups)
        return root.toString()
    }
}
