# class-tensei-reviewer — AI first review service (REQ-0009, DG-4). Small: python slim + anthropic SDK + PyYAML.
FROM python:3.12-slim-bookworm
LABEL jp.class-tensei.role=reviewer
RUN pip install --no-cache-dir anthropic==2.12.0 pyyaml==6.0.3 && useradd -u 1000 -m reviewer
WORKDIR /app
COPY reviewer.py server.py config.yaml prompt_ja.md /app/
USER reviewer
ENV PYTHONUNBUFFERED=1
EXPOSE 8950
CMD ["python", "/app/server.py"]
