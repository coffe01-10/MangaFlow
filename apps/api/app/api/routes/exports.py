import hashlib
import json
import os
import zipfile
from contextlib import suppress
from pathlib import Path
from uuid import uuid4

from fastapi import APIRouter, Depends, HTTPException, status
from fastapi.responses import FileResponse
from PIL import Image
from sqlalchemy import delete, select
from sqlalchemy.orm import Session
from starlette.background import BackgroundTask

from app.api.helpers import ensure_project_scope
from app.config import get_settings
from app.database import get_db
from app.models import (
    Asset,
    Chapter,
    ExportBundle,
    GenerationRecord,
    MangaPage,
    Project,
    utcnow,
)
from app.schemas import ExportRead, ExportRequest
from app.services.export_provenance import (
    build_export_provenance,
    build_provenance_zip,
    disclosure_files,
    provenance_json_bytes,
    provenance_sidecar_for,
    provenance_token_fragment,
    remove_provenance_sidecar,
    write_provenance_sidecar,
)
from app.services.manga_export import (
    WebtoonExportError,
    build_webtoon_zip,
    resolve_webtoon_params,
    sweep_stale_webtoon_artifacts,
)
from app.services.media import sanitize_stored_filename
from app.services.page_completion import (
    load_chapter_production,
    load_page_production,
    production_error_detail,
)

router = APIRouter()



def _image_suffix(mime_type: str | None) -> str:
    return {"image/jpeg": "jpg", "image/webp": "webp"}.get(mime_type or "", "png")


def _safe_archive_name(original_name: str, mime_type: str | None = None) -> str:
    r"""Neutralize a stored asset name before it becomes a zip member.

    Upload-side sanitizing only covers new uploads; legacy rows can still
    carry backslash separators that Windows extractors treat as paths,
    letting members extract outside the target directory.
    """

    name = sanitize_stored_filename(original_name, default="page.png")
    if mime_type:
        return f"{Path(name).stem}.{_image_suffix(mime_type)}"
    return name


def _asset_path(asset: Asset) -> Path:
    settings = get_settings()
    root = settings.upload_root if asset.source == "USER_UPLOAD" else settings.storage_root
    path = (root / asset.storage_key).resolve()
    if not path.is_relative_to(root.resolve()) or not path.is_file():
        raise HTTPException(status_code=409, detail="采用的页面素材文件不存在")
    return path


def _stored_export_path(root: Path, storage_key: str) -> Path | None:
    root = root.resolve()
    path = (root / storage_key).resolve()
    return path if path.is_relative_to(root) and path.is_file() else None


def _selected_pages(db: Session, chapter: Chapter):
    pages = load_chapter_production(db, chapter.id)
    if not pages:
        raise HTTPException(status_code=409, detail="章节还没有页面规划")
    result = []
    for entry in pages:
        page, candidate, asset = entry.page, entry.candidate, entry.asset
        if not entry.readiness.ready:
            detail = production_error_detail(entry.readiness)
            detail["message"] = f"第 {page.page_number} 页尚未达到生产通过状态"
            detail["page_number"] = page.page_number
            raise HTTPException(status_code=409, detail=detail)
        result.append((page, candidate, asset))
    return result


@router.get("/pages/{page_id}/export.png")
def download_selected_page(
    page_id: str,
    db: Session = Depends(get_db),
    project_id: str | None = None,
) -> FileResponse:
    page = db.get(MangaPage, page_id)
    if not page:
        raise HTTPException(status_code=404, detail="页面不存在")
    # The owning chapter's project is the page's scope (issue #143), resolved
    # the same way create_export derives the project.
    ensure_project_scope(db, page, project_id, label="页面")
    production = load_page_production(db, page)
    if not production.readiness.ready:
        raise HTTPException(status_code=409, detail=production_error_detail(production.readiness))
    asset = production.asset
    path = _asset_path(asset)
    # The route path is fixed (…/export.png) but the delivered filename must
    # match the actual bytes: webp/jpeg candidates delivered as .png break
    # extension-based viewers.
    suffix = _image_suffix(asset.mime_type)
    return FileResponse(
        path,
        media_type=asset.mime_type or "image/png",
        filename=f"page-{page.page_number:04d}.{suffix}",
    )


def _write_export_atomically(destination: Path, write):
    """Write through a unique temp file and rename into place.

    Concurrent writes to the same destination would otherwise interleave
    truncate-mode writes and leave a permanently corrupt artifact whose
    recorded sha256 never matches any complete output; destinations carry a
    per-export serial so live bundles are never rewritten underneath a
    download.
    """

    temp = destination.with_name(f".{destination.name}.{uuid4().hex}.tmp")
    try:
        write(temp)
        os.replace(temp, destination)
    except BaseException:
        temp.unlink(missing_ok=True)
        raise


def _hash_file(path: Path) -> tuple[int, str]:
    digest = hashlib.sha256()
    size = 0
    with path.open("rb") as file:
        for chunk in iter(lambda: file.read(1024 * 1024), b""):
            digest.update(chunk)
            size += len(chunk)
    return size, digest.hexdigest()


def _cleanup_temp(path: Path) -> BackgroundTask:
    """Background task for FileResponse: remove a per-download temp file."""

    return BackgroundTask(path.unlink, missing_ok=True)


@router.post(
    "/chapters/{chapter_id}/exports",
    response_model=ExportRead,
    status_code=status.HTTP_201_CREATED,
)
def create_export(
    chapter_id: str,
    payload: ExportRequest,
    db: Session = Depends(get_db),
    reuse_existing: bool = False,
    project_id: str | None = None,
) -> ExportBundle:
    """Export a chapter's selected pages into a bundle artifact.

    ``reuse_existing`` is a worker-side idempotency switch (default off, so
    direct HTTP callers keep the historical one-row-per-POST behavior). The
    artifact key starts with a token derived from the selected candidates and
    export parameters. A matching bundle is reused when its files still exist.
    The workflow export node passes True so a retry can use the result of a
    previous attempt that committed the bundle before recording job completion.
    Concurrent retries can still create distinct bundles.
    """
    chapter = db.get(Chapter, chapter_id)
    if not chapter or chapter.deleted_at is not None:
        raise HTTPException(status_code=404, detail="章节不存在")
    # Checked before any bundle/artifact minting so a foreign caller cannot
    # create exports under another project's chapter (issue #143).
    ensure_project_scope(db, chapter, project_id, label="章节")
    project = db.get(Project, chapter.project_id)
    if not project or project.deleted_at is not None:
        raise HTTPException(status_code=404, detail="项目不存在")
    selected = _selected_pages(db, chapter)
    settings = get_settings()
    output_dir = settings.storage_root / "exports" / project.id / chapter.id
    output_dir.mkdir(parents=True, exist_ok=True)
    webtoon_params = None
    if payload.export_type == "WEBTOON":
        try:
            webtoon_params = resolve_webtoon_params(
                preset=payload.preset,
                width=payload.width,
                format=payload.format,
                quality=payload.quality,
                gap_px=payload.gap_px,
                max_slice_height=payload.max_slice_height,
            )
        except WebtoonExportError as error:
            raise HTTPException(status_code=422, detail=error.detail) from error
    token_material = "|".join(candidate.id for _, candidate, _ in selected)
    if webtoon_params is not None:
        token_material += f"|{webtoon_params.canonical()}"
    # P0-3: 留痕/披露参数改变产物内容，必须参与幂等 token——否则同一候选
    # 集开/关 provenance 命中同一前缀，reuse_existing 会返回无留痕的陈旧包。
    token_material += (
        f"|{provenance_token_fragment(payload.include_provenance, payload.disclosure_platform)}"
    )
    token = hashlib.sha256(token_material.encode("utf-8")).hexdigest()[:12]
    if reuse_existing:
        key_prefix = f"exports/{project.id}/{chapter.id}/{token}-"
        existing_bundles = db.scalars(
            select(ExportBundle)
            .where(
                ExportBundle.chapter_id == chapter.id,
                ExportBundle.export_type == payload.export_type,
                ExportBundle.storage_key.like(f"{key_prefix}%"),
            )
            .order_by(ExportBundle.created_at.desc(), ExportBundle.id.desc())
        )
        needs_sidecar = payload.export_type == "PDF" and payload.include_provenance
        for existing in existing_bundles:
            path = _stored_export_path(settings.storage_root, existing.storage_key)
            if path is None or (needs_sidecar and provenance_sidecar_for(path) is None):
                continue
            return existing

    provenance_document = None
    if payload.include_provenance:
        provenance_document = build_export_provenance(
            db,
            project=project,
            chapter=chapter,
            pages=[page for page, _, _ in selected],
            disclosure_platform=payload.disclosure_platform,
        )

    serial = f"{utcnow().strftime('%Y%m%d%H%M%S')}-{uuid4().hex[:8]}"
    if payload.export_type == "WEBTOON":
        destination = output_dir / f"{token}-{serial}-webtoon.zip"
        # 契约 §6：开始前先清理同目录上轮崩溃残留的孤儿临时文件。
        sweep_stale_webtoon_artifacts(output_dir, keep_name=destination.name)

        def _write_webtoon(temp: Path) -> None:
            try:
                build_webtoon_zip(
                    temp,
                    pages=[page for page, _, _ in selected],
                    assets=[asset for _, _, asset in selected],
                    params=webtoon_params,
                    asset_path=_asset_path,
                    project_name=project.name,
                    chapter_id=chapter.id,
                    chapter_title=chapter.title,
                    project_id=project.id,
                    provenance=provenance_document,
                )
            except WebtoonExportError as error:
                raise HTTPException(status_code=error.status_code, detail=error.detail) from error

        _write_export_atomically(destination, _write_webtoon)
    elif payload.export_type == "PNG":
        destination = output_dir / f"{token}-{serial}-pages.zip"

        def _write_zip(temp: Path) -> None:
            with zipfile.ZipFile(temp, "w", zipfile.ZIP_DEFLATED) as archive:
                for page, _, asset in selected:
                    archive.write(
                        _asset_path(asset),
                        arcname=(
                            f"{page.page_number:04d}-"
                            f"{_safe_archive_name(asset.original_name, asset.mime_type)}"
                        ),
                    )
                if provenance_document is not None:
                    archive.writestr(
                        "provenance.json", provenance_json_bytes(provenance_document)
                    )
                    for name, content in disclosure_files(provenance_document):
                        archive.writestr(name, content)

        _write_export_atomically(destination, _write_zip)
    elif payload.export_type == "PDF":
        destination = output_dir / f"{token}-{serial}-chapter.pdf"

        def _write_pdf(temp: Path) -> None:
            # Encode page by page in append mode: save_all keeps every
            # decoded bitmap referenced until the final write, so a long
            # chapter's peak memory is one page, not the whole chapter.
            for index, (_, _, asset) in enumerate(selected):
                with Image.open(_asset_path(asset)) as page_image:
                    # format= is explicit because the temp filename's suffix
                    # is ".tmp", from which Pillow cannot infer the encoder.
                    page_image.save(temp, format="PDF", append=index > 0)

        _write_export_atomically(destination, _write_pdf)
        if provenance_document is not None:
            # PDF 无法内嵌 JSON 成员，留痕走同名伴随文件；该文件是导出产物
            # 的一部分，失败时让整次导出失败而不是静默丢失证据链。此时主 PDF
            # 已 rename 到位但 bundle 行尚未写入——不清理会变成无任何登记的
            # 孤儿文件（_prune_superseded_exports 只认有行的 storage_key）。
            try:
                write_provenance_sidecar(destination, provenance_document)
            except BaseException:
                destination.unlink(missing_ok=True)
                raise
    else:
        destination = output_dir / f"{token}-{serial}-project.json"
        manifest: dict[str, dict] = {}
        for _, candidate, asset in selected:
            related_ids = [asset.id]
            if candidate.generation_record_id:
                record = db.get(GenerationRecord, candidate.generation_record_id)
                if record:
                    related_ids.extend(record.reference_asset_ids)
            for asset_id in related_ids:
                related = db.get(Asset, asset_id)
                if related:
                    manifest[related.id] = {
                        "id": related.id,
                        "kind": related.kind,
                        "original_name": related.original_name,
                        "mime_type": related.mime_type,
                        "byte_size": related.byte_size,
                        "sha256": related.sha256,
                        "source": related.source,
                    }
        document = {
            "schema_version": "1.1" if provenance_document is not None else "1.0",
            "project": {"id": project.id, "name": project.name},
            "chapter": {"id": chapter.id, "title": chapter.title},
            "pages": [
                {
                    "id": page.id,
                    "page_number": page.page_number,
                    "source_coverage": page.source_coverage,
                    "selected_candidate": {
                        "id": candidate.id,
                        "model_alias": candidate.model_alias,
                        "resolution": candidate.resolution.value,
                        "asset_id": asset.id,
                    },
                }
                for page, candidate, asset in selected
            ],
            "asset_manifest": list(manifest.values()),
        }
        if provenance_document is not None:
            document["provenance"] = provenance_document
        payload_text = json.dumps(document, ensure_ascii=False, indent=2)

        def _write_json(temp: Path) -> None:
            temp.write_text(payload_text, encoding="utf-8")

        _write_export_atomically(destination, _write_json)

    byte_size, digest = _hash_file(destination)
    bundle = ExportBundle(
        project_id=project.id,
        chapter_id=chapter.id,
        export_type=payload.export_type,
        storage_key=destination.relative_to(settings.storage_root).as_posix(),
        byte_size=byte_size,
        sha256=digest,
        page_count=len(selected),
    )
    db.add(bundle)
    db.commit()
    db.refresh(bundle)
    _prune_superseded_exports(db, settings, chapter.id, payload.export_type, bundle.id)
    return bundle


EXPORT_KEEP_PER_CHAPTER_TYPE = 20


def _prune_superseded_exports(
    db: Session, settings, chapter_id: str, export_type: str, keep_id: str
) -> None:
    """Bound export disk usage: keep the newest bundles per chapter+type.

    Unique destination names mean every export owns its file forever, so a
    repeated export button would otherwise grow storage without bound — no
    other cleanup pass exists for these artifacts. Rows are removed first
    (one commit); files are unlinked after, so a crash leaves at worst a
    harmless orphan file, never a dangling bundle row.
    """

    superseded = list(
        db.scalars(
            select(ExportBundle)
            .where(
                ExportBundle.chapter_id == chapter_id,
                ExportBundle.export_type == export_type,
                ExportBundle.id != keep_id,
            )
            # The just-created bundle occupies one slot of the cap.
            .order_by(ExportBundle.created_at.desc(), ExportBundle.id.desc())
            .offset(EXPORT_KEEP_PER_CHAPTER_TYPE - 1)
        )
    )
    if not superseded:
        return
    exports_root = (settings.storage_root / "exports").resolve()
    removed_keys = [row.storage_key for row in superseded]
    db.execute(
        delete(ExportBundle).where(
            ExportBundle.id.in_([row.id for row in superseded])
        )
    )
    db.commit()
    for key in removed_keys:
        path = (settings.storage_root / key).resolve()
        if path.is_relative_to(exports_root) and path.is_file():
            with suppress(OSError):
                path.unlink()
        # PDF 导出可能留有同名 .provenance.json 伴随文件（P0-3）；它与
        # 主产物同属一次导出，随主产物一并清理。
        remove_provenance_sidecar(settings.storage_root, key)


@router.get("/projects/{project_id}/exports", response_model=list[ExportRead])
def list_exports(project_id: str, db: Session = Depends(get_db)) -> list[ExportBundle]:
    # Issue #246-3: the listing is served by object/project id with no row
    # liveness gate of its own — an archived project must not keep answering
    # with its export bundles (the download route hides them through
    # ensure_project_scope's project-liveness check).
    project = db.get(Project, project_id)
    if not project or project.deleted_at is not None:
        raise HTTPException(status_code=404, detail="项目不存在")
    return list(
        db.scalars(
            select(ExportBundle)
            .where(ExportBundle.project_id == project_id)
            .order_by(ExportBundle.created_at.desc())
        )
    )


@router.get("/exports/{export_id}/download")
def download_export(
    export_id: str, db: Session = Depends(get_db), project_id: str | None = None
) -> FileResponse:
    bundle = db.get(ExportBundle, export_id)
    if not bundle:
        raise HTTPException(status_code=404, detail="导出记录不存在")
    ensure_project_scope(db, bundle, project_id, label="导出记录")
    path = _stored_export_path(get_settings().storage_root, bundle.storage_key)
    if path is None:
        raise HTTPException(status_code=404, detail="导出文件不存在")
    # P0-3: a PDF export written with include_provenance owns a server-side
    # ``{name}.provenance.json`` sidecar. The proof bundle must reach the user
    # — a bare FileResponse would strand it on the server — so the download
    # repacks PDF + provenance.json + disclosure-<platform>.txt into a zip.
    # Other types embed provenance inside the main artifact already.
    sidecar = (
        provenance_sidecar_for(path) if bundle.export_type == "PDF" else None
    )
    if sidecar is not None:
        zip_temp = path.with_name(f".{path.stem}.{uuid4().hex}.zip")
        try:
            build_provenance_zip(zip_temp, path, sidecar)
        except BaseException:
            zip_temp.unlink(missing_ok=True)
            raise
        return FileResponse(
            zip_temp,
            media_type="application/zip",
            filename=f"{path.stem}-with-provenance.zip",
            background=_cleanup_temp(zip_temp),
        )
    media_types = {
        "PNG": "application/zip",
        "PDF": "application/pdf",
        "JSON": "application/json",
        "WEBTOON": "application/zip",
    }
    return FileResponse(path, media_type=media_types[bundle.export_type], filename=path.name)
