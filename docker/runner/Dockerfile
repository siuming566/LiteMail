FROM python:3.12-slim

RUN apt-get update && apt-get install -y --no-install-recommends \
        bash \
        jq \
        grep \
        sed \
        gawk \
        unzip \
        coreutils \
    && rm -rf /var/lib/apt/lists/*

RUN pip install --no-cache-dir \
        pandas \
        numpy \
        openpyxl \
        xlsxwriter \
        pypdf \
        pdfplumber \
        python-docx \
        Pillow \
        beautifulsoup4 \
        python-dateutil

RUN groupadd --gid 1000 runner \
    && useradd --uid 1000 --gid 1000 --create-home --shell /bin/bash runner \
    && mkdir -p /workspace/input /workspace/work /workspace/output \
    && chown -R runner:runner /workspace

USER runner
WORKDIR /workspace
CMD ["sleep", "infinity"]
