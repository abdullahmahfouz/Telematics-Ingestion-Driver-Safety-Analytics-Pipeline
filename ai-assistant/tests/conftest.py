import os

# app.config builds Settings() at import time and both of these are required. Tests never call
# Gemini or verify real tokens, so placeholders are enough.
os.environ.setdefault("GEMINI_API_KEY", "test-gemini-key")
os.environ.setdefault("JWT_SIGNING_KEY", "test-signing-key-test-signing-key")
