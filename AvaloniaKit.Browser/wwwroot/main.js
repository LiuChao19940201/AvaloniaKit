import { dotnet } from './_framework/dotnet.js'

const is_browser = typeof window !== "undefined";
if (!is_browser) throw new Error("Expected to be running in a browser");

try {
    const dotnetRuntime = await dotnet
        .withDiagnosticTracing(false)
        .withApplicationArgumentsFromQuery()
        .create();

    const config = dotnetRuntime.getConfig();
    await dotnetRuntime.runMain(config.mainAssemblyName, [window.location.search]);
} catch (err) {
    console.error("AvaloniaKit.Browser startup failed:", err);
    const out = document.getElementById("out");
    if (out) {
        out.innerHTML = `<div style="padding:24px;font-family:sans-serif;color:#b91c1c;">
            <h3>Web 应用启动失败</h3>
            <pre style="white-space:pre-wrap;word-break:break-all;">${String(err?.stack || err)}</pre>
        </div>`;
    }
    throw err;
}
