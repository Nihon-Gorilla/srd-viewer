"""Patch the Sony SRD Unity Plugin copy in a project so the device temperature is read off the main thread.

GetDeviceTemperature is called every frame in MobileSRDCompositer and can block for minutes inside xr_runtime.dll,
which freezes the window ("not responding"). Usage: python tools/patch-srd-plugin.py maps/Assets/SRDisplayUnityPlugin
"""
import sys, pathlib
p = pathlib.Path(sys.argv[1]) / "Runtime" / "MobileSRDCompositer.cs"
s = p.read_text(encoding="utf-8-sig")
if "srd-viewer patch" in s:
    print("already patched:", p); sys.exit(0)
A = """            _srdManager.Session.GetDeviceTemperature(out float temperature);
            _srdShader.SetFloat("_param19", temperature);"""
B = """            _srdShader.SetFloat("_param19", SrdMapsCachedTemperature(_srdManager)); // srd-viewer patch: read off the main thread"""
HELPER = '        // srd-viewer patch: GetDeviceTemperature talks to the device and can block for minutes,\n        // which froze the whole window ("not responding"). Read it on a worker thread once a second.\n        static float s_srdMapsTemp = float.NaN;\n        static System.Threading.Thread s_srdMapsTempThread;\n        static float SrdMapsCachedTemperature(SRDManagerBase manager)\n        {\n            if (s_srdMapsTempThread == null)\n            {\n                if (manager.Session.GetDeviceTemperature(out float first) == SrdXrResult.SUCCESS) s_srdMapsTemp = first;\n                s_srdMapsTempThread = new System.Threading.Thread(() =>\n                {\n                    while (true)\n                    {\n                        System.Threading.Thread.Sleep(1000);\n                        try\n                        {\n                            var session = ((object)manager) != null ? manager.Session : null;\n                            if (session != null && session.GetDeviceTemperature(out float t) == SrdXrResult.SUCCESS) s_srdMapsTemp = t;\n                        }\n                        catch { }\n                    }\n                }) { IsBackground = true, Name = "SrdTemperature" };\n                s_srdMapsTempThread.Start();\n            }\n            return float.IsNaN(s_srdMapsTemp) ? 0f : s_srdMapsTemp;\n        }\n\n'
assert A in s, "unexpected plugin version: " + str(p)
s = s.replace(A, B, 1).replace("        public void Start()\n", HELPER + "        public void Start()\n", 1)
p.write_text(s, encoding="utf-8")
print("patched:", p)
