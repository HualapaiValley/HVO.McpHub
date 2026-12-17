"""Offline checks for the checked-in Docker and Compose security defaults."""

from pathlib import Path
import re
import subprocess
import unittest
from urllib.parse import urlsplit


ROOT = Path(__file__).resolve().parents[3]
DEPLOY = ROOT / "deploy/hvo-docker"
RUNNER = DEPLOY / "rehearsal/run-container-rehearsal.sh"
HOST_PROJECT = "src/HVO.McpHub.Host/HVO.McpHub.Host.csproj"


class ContainerPackagingTests(unittest.TestCase):
    def test_locked_restore_is_cached_before_copying_source(self):
        dockerfile = (ROOT / "Dockerfile").read_text()
        self.assertRegex(dockerfile, r"(?m)^FROM mcr\.microsoft\.com/dotnet/sdk:10\.0\.402-noble AS build$")
        restore = dockerfile.index(f"RUN dotnet restore {HOST_PROJECT} --locked-mode\n")
        for name in ("global.json", "Directory.Build.props", "Directory.Build.targets",
                     "Directory.Packages.props", "NuGet.config", "HVO.McpHub.sln"):
            self.assertIn(name, dockerfile[:restore])
        for project in ROOT.glob("src/*/*.csproj"):
            directory = project.parent.relative_to(ROOT).as_posix()
            self.assertIn(
                f"COPY {directory}/*.csproj {directory}/packages.lock.json {directory}/",
                dockerfile[:restore],
            )
        self.assertIn(
            f"COPY src/ src/\nRUN dotnet publish {HOST_PROJECT} "
            "-c Release --no-restore -o /app/publish --no-self-contained",
            dockerfile[restore:],
        )

    def test_runtime_has_non_root_shell_free_liveness_probe(self):
        runtime = (ROOT / "Dockerfile").read_text().split("\nFROM ")[-1]
        self.assertTrue(runtime.startswith("mcr.microsoft.com/dotnet/aspnet:10.0.13-noble-chiseled AS runtime\n"))
        for line in (
            "USER $APP_UID",
            'ENV DOTNET_EnableDiagnostics=0 ASPNETCORE_URLS="" ASPNETCORE_HTTP_PORTS="" ASPNETCORE_HTTPS_PORTS=""',
            "EXPOSE 8080 8443", "COPY --from=build /app/publish/ ./",
            'ENTRYPOINT ["dotnet", "/app/HVO.McpHub.Host.dll"]',
        ):
            self.assertIn(line, runtime.splitlines())
        self.assertRegex(runtime, r'HEALTHCHECK[^\n]*\\\n\s+CMD \["dotnet", "/app/HVO\.McpHub\.Host\.dll", "--healthcheck"\]')
        self.assertNotRegex(runtime, r"(?m)^RUN\s")
        for label in ("source", "title", "description", "revision", "version"):
            self.assertIn(f"org.opencontainers.image.{label}=", runtime)

    def test_compose_keeps_loopback_and_hardened_runtime_defaults(self):
        compose = (DEPLOY / "compose.yaml").read_text()
        for line in (
            "    init: true", "    read_only: true", "    cap_drop: [ALL]",
            '    security_opt: ["no-new-privileges:true"]', '    tmpfs: ["/tmp:size=16m,noexec,nosuid,nodev"]',
            "      driver: json-file", '        max-size: "10m"', '        max-file: "3"',
            "      context: ../..", "      dockerfile: Dockerfile",
            '      - "${MCPHUB_PRIVATE_BIND:-127.0.0.1}:${MCPHUB_PRIVATE_PORT:-8080}:8080"',
            '      - "${MCPHUB_PUBLIC_BIND:-127.0.0.1}:${MCPHUB_PUBLIC_PORT:-8443}:8443"',
            '      - "${MCPHUB_SECRETS_DIR:-./secrets}:/run/secrets:ro"',
            '      Listeners__BindAddress: "0.0.0.0"', '      Listeners__PrivatePort: "8080"',
            '      Listeners__PublicPort: "8443"', '      Auth__RequireHttpsMetadata: "true"',
            '      Providers__Roof__AllowControl: "false"',
        ):
            self.assertIn(line, compose.splitlines())
        self.assertNotRegex(compose, r"(?m)^\s*(?:privileged|network_mode|env_file|cap_add):")
        self.assertNotRegex(compose, r"(?im)^\s+\w*(?:apikey|password|username|token|credential)\w*:")

    def test_env_example_uses_non_secret_compose_defaults(self):
        compose = (DEPLOY / "compose.yaml").read_text()
        defaults = dict(re.findall(r"\$\{(MCPHUB_\w+):-([^}]+)}", compose))
        settings = {}
        for line in (DEPLOY / ".env.example").read_text().splitlines():
            if line and not line.startswith("#"):
                key, value = line.split("=", 1)
                self.assertNotIn(key, settings)
                settings[key] = value
        self.assertEqual(defaults, settings)
        for value in settings.values():
            if "://" in value:
                url = urlsplit(value)
                self.assertTrue(url.hostname.endswith(".example"))
                self.assertIsNone(url.username)
                self.assertIsNone(url.password)
        for key in ("Auth__AllowedOrigins__0", "Providers__Cameras__AllowedCameras__0"):
            self.assertIn(f"      {key}:", compose.splitlines())

    def test_dockerignore_excludes_local_data_and_secrets(self):
        patterns = (ROOT / ".dockerignore").read_text().splitlines()
        for pattern in (
            ".git", "**/.env", "**/.env.*", "**/*.env", "**/.env-handoff", "**/secrets",
            "**/secrets.json", "**/Diagnostics__ApiKey", "**/Providers__Cameras__Username",
            "**/Providers__Cameras__Password", "**/Providers__Weather__ApiKey", "**/*.key", "**/*.pem", "**/*.pfx", "**/appsettings.Local.json",
            "**/appsettings.*.Local.json", "**/bin", "**/obj", "**/artifacts",
            "**/TestResults", "**/*.log", "**/*.db", "**/*.sqlite",
        ):
            self.assertIn(pattern, patterns)

    def test_packaging_files_use_public_placeholders(self):
        private_literals = re.compile(
            r"(?<![\w.])(?:192\.168|100\.\d{1,3})\.\d{1,3}\.\d{1,3}(?![\w.])"
            r"|\bhome-[\w-]+|/(?:home|srv)/|\b[\w.+-]+@[\w.-]+\.[a-zA-Z]{2,}\b"
        )
        for path in (ROOT / "Dockerfile", DEPLOY / "compose.yaml", DEPLOY / ".env.example",
                     DEPLOY / "README.md", RUNNER):
            with self.subTest(file=path.name):
                self.assertIsNone(private_literals.search(path.read_text()))

    def test_rehearsal_shell_syntax(self):
        subprocess.run(["bash", "-n", RUNNER], check=True)

    def test_rehearsal_keeps_secret_fixtures_out_of_the_build_context(self):
        script = RUNNER.read_text()
        resolve = script.index('scratch_root=$(CDPATH= cd -- "${TMPDIR:-/tmp}" && pwd -P)')
        guard = script.index('if [[ "$scratch_root" == "$repo_root" || "$scratch_root" == "$repo_root/"* ]]; then')
        reject = script.index('fail "TMPDIR must be outside the Docker build context"')
        allocate = script.index('scratch=$(mktemp -d "$scratch_root/mcphub-rehearsal.XXXXXXXX")')
        build = script.index('"${compose[@]}" build --no-cache mcphub')
        self.assertTrue(resolve < guard < reject < allocate < build)
        for fixture in ('> "$MCPHUB_SECRETS_DIR/', '> "$scratch/secret-patterns"', '> "$scratch/diagnostics-header"'):
            with self.subTest(fixture=fixture):
                self.assertLess(build, script.index(fixture))


if __name__ == "__main__":
    unittest.main()
