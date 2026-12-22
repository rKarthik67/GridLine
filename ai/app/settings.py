"""
Settings for the preconic-ai FastAPI service.

Everything is optional except `database_url` and `ai_shared_secret` -- the two things
every deployment needs regardless of which LLM provider is in use. LLM provider fields
are validated lazily (in llm/client.py, when a client is actually constructed) rather
than eagerly here, so an `ollama`-only dev box doesn't need Azure variables set, and an
`azure-openai`-only deployment doesn't need Claude/Ollama variables set. This fixes the
demo's bug of unconditionally requiring AZURE_OPENAI_* even when a different provider
was selected.
"""
from __future__ import annotations

from pydantic_settings import BaseSettings, SettingsConfigDict


class Settings(BaseSettings):
    model_config = SettingsConfigDict(env_file=".env", env_file_encoding="utf-8", extra="ignore")

    # --- required ---------------------------------------------------------
    database_url: str
    ai_shared_secret: str

    # --- .NET API ----------------------------------------------------------
    api_base_url: str = "http://app:8080/api"

    # --- LLM provider selection ---------------------------------------------
    # one of: azure-openai | claude | opus | ollama | lmstudio
    # (claude and opus both use the Azure AI Foundry Claude endpoint/key below; opus picks azure_opus_model)
    llm_provider: str = "azure-openai"

    # Azure OpenAI (used when llm_provider == "azure-openai")
    azure_openai_endpoint: str | None = None
    azure_openai_deployment: str | None = None
    azure_openai_key: str | None = None

    # Claude via Azure AI Foundry (used when llm_provider == "claude")
    azure_claude_endpoint: str | None = None
    azure_claude_api_key: str | None = None
    azure_claude_model: str | None = None
    azure_opus_model: str | None = None

    # Ollama (local)
    ollama_base_url: str = "http://localhost:11434/v1"
    ollama_model: str | None = None

    # LM Studio (local)
    lmstudio_base_url: str = "http://localhost:1234/v1"
    lmstudio_model: str | None = None

    # --- embeddings ----------------------------------------------------------
    embed_model: str = "BAAI/bge-base-en-v1.5"
    embed_cache_dir: str = "/models"


def get_settings() -> Settings:
    return Settings()  # type: ignore[call-arg]
