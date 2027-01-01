"""Build isolated Windows Native AOT update fixtures. No live Windows or LDAP credentials are used."""
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
TEST_AUTH = """namespace Wnginx;

internal static class WindowsAuthenticator
{
    public static bool ValidateCredentials(string domain, string userName, string password) =>
        domain == "WNGINX.TEST" && userName == "tester" && password == "fixture-pass";
}
"""


def stage_sources(folder: Path):
    # Only project inputs belong here. Never copy an installation, a data directory or previous binaries.
    patterns = ["*.cs", "Hosting/*.cs", "Runtime/*.cs", "Updater/*.cs", "Updater/Wnginx.Updater.csproj",
                "Wnginx.csproj", "publish.ps1", "README.md", "schemas/v1/wnginx.deploy.xsd",
                "examples/site.cjs", "examples/wnginx.deploy.xml"]
    for asset in ET.parse(ROOT / "Wnginx.csproj").iter("WebAsset"):
        patterns.extend(asset.attrib["Include"].split(";"))
    auth = Path("Runtime/WindowsAuthenticator.cs")
    for pattern in patterns:
        for source in ROOT.glob(pattern):
            relative = source.relative_to(ROOT)
            if relative == auth:
                continue
            if not source.resolve().is_relative_to(ROOT) or ".." in relative.parts:
                raise ValueError(f"Unexpected source path: {relative}")
            destination = folder / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)
    (folder / auth).write_text(TEST_AUTH, encoding="utf-8")


def run(folder: Path):
    shell = shutil.which("pwsh.exe") or shutil.which("powershell.exe")
    if not shell:
        raise SystemExit("PowerShell is required to publish the native test fixtures.")
    stage_sources(folder)

    def publish(version: str) -> Path:
        archive = folder / f"fixture-{version}.zip"
        subprocess.run([shell, "-NoProfile", "-NonInteractive", "-File", str(folder / "publish.ps1"),
                        "-Version", version, "-ArchivePath", str(archive)], cwd=folder, check=True)
        return archive

    current = publish("1.9.1")
    newer = publish("1.9.2")
    # Only the runtime handshake should fail. Keep the EXE version resource and manifest consistent.
    product = folder / "ProductInfo.cs"
    source = product.read_text(encoding="utf-8")
    expression = "typeof(ProductInfo).Assembly.GetName().Version!.ToString(3)"
    if source.count(expression) != 1:
        raise RuntimeError("Update the bad-start fixture for the new backend version expression.")
    product.write_text(source.replace(expression, '"0.0.0"'), encoding="utf-8")
    bad_start = publish("1.9.3")

    (folder / ".wnginx-test-fixture").write_text(hashlib.sha256(current.read_bytes()).hexdigest(), encoding="ascii")
    subprocess.run([sys.executable, "-B", str(ROOT / "tests/update_checks.py"),
                    str(current), str(newer), str(bad_start)], cwd=folder, check=True)


if __name__ == "__main__":
    if os.name != "nt":
        raise SystemExit("Windows x64 and the Native AOT build tools are required.")
    if Path(tempfile.gettempdir()).resolve().is_relative_to(ROOT):
        raise SystemExit("Set TEMP to a directory outside the project for isolated update tests.")
    with tempfile.TemporaryDirectory(prefix="wnginx-upgrade-") as temporary:
        run(Path(temporary))
