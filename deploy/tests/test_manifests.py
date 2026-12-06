import subprocess
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from deploy.k8s import release

ROOT = Path(__file__).resolve().parents[2]


def render(path: Path) -> str:
    result = subprocess.run(
        ["kubectl", "kustomize", str(path)],
        cwd=ROOT,
        text=True,
        encoding="utf-8",
        capture_output=True,
    )
    if result.returncode:
        raise AssertionError(result.stderr.strip())
    return result.stdout


class ManifestTests(unittest.TestCase):
    def test_cd_test_overlay_renders(self):
        output = render(ROOT / "deploy/k8s/overlays/cd-test")
        self.assertIn("namespace: teammemory-cd", output)
        self.assertIn("name: mock-llm", output)
        self.assertIn("name: k8s-smoke", output)
        self.assertIn('TEAMMEMORY_DEMO: "true"', output)
        self.assertIn("LlmApi__Endpoint: http://mock-llm:8080/chat/completions", output)
        self.assertIn("ghcr.io/range18/teammemory-analytics:cd-test", output)
        self.assertNotIn("k8s-local", output)

    def test_production_overlay_renders(self):
        output = render(ROOT / "deploy/k8s/overlays/production")
        self.assertIn("namespace: teammemory", output)
        self.assertIn("name: caddy", output)
        self.assertIn("hostAliases:", output)
        self.assertIn("api.telegram.org", output)
        self.assertIn("imagePullSecrets:", output)
        self.assertIn("ghcr.io/range18/teammemory-analytics:production", output)
        self.assertIn("APP_DOMAIN: 81-26-181-247.sslip.io", output)
        self.assertIn("WEBHOOK_BASE_URL: https://81-26-181-247.sslip.io", output)
        self.assertNotIn("mock-llm", output)
        self.assertNotIn("k8s-smoke", output)
        self.assertNotIn("k8s-local", output)
        self.assertNotIn(":latest", output)

    def test_digest_overlay_pins_all_application_images(self):
        images = {service: "sha256:" + "a" * 64 for service in release.SERVICES}
        temp = release.build_temp_overlay("production", images, "digest")
        try:
            output = render(temp)
        finally:
            release.cleanup_temp(temp)
        for service in release.SERVICES:
            self.assertIn(f"image: ghcr.io/range18/teammemory-{service}@sha256:{'a' * 64}", output)

    def test_tag_overlay_uses_release_tag(self):
        images = {service: "v1.2.3" for service in release.SERVICES}
        temp = release.build_temp_overlay("cd-test", images, "tag")
        try:
            output = render(temp)
        finally:
            release.cleanup_temp(temp)
        for service in release.SERVICES:
            self.assertIn(f"image: ghcr.io/range18/teammemory-{service}:v1.2.3", output)

    def test_invalid_digest_is_rejected(self):
        with self.assertRaises(release.DeploymentError):
            release.build_temp_overlay(
                "production",
                {service: "latest" for service in release.SERVICES},
                "digest",
            )

    def test_production_secret_maps_env_file_keys(self):
        values = {
            "POSTGRES_USER": "teammemory",
            "POSTGRES_PASSWORD": "postgres-password",
            "RABBITMQ_DEFAULT_USER": "teammemory",
            "RABBITMQ_DEFAULT_PASS": "rabbit-password",
            "RABBITMQ_ERLANG_COOKIE": "c" * 64,
            "TELEGRAM_BOT_TOKEN": "123456789:" + "a" * 32,
            "TELEGRAM_WEBHOOK_SECRET": "webhook-secret",
            "LLM_API_KEY": "llm-key",
            "ACME_EMAIL": "ops@example.com",
        }
        resource = release.production_secret("teammemory", values)
        data = resource["stringData"]
        self.assertEqual(data["TelegramWebhook__SecretToken"], "webhook-secret")
        self.assertEqual(data["LlmApi__ApiKey"], "llm-key")
        self.assertIn("Database=analytics", data["ConnectionStrings__Analytics"])
        self.assertIn("Database=group_dashboard", data["ConnectionStrings__Postgres"])


if __name__ == "__main__":
    unittest.main()
