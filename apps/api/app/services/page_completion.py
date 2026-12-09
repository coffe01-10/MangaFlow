from collections import defaultdict
from dataclasses import dataclass

from sqlalchemy import and_, case, func, select
from sqlalchemy.orm import Session, defer

from app.models import Asset, Chapter, InspectionResult, MangaPage, PageCandidate
from app.schemas import (
    ChapterProductionReadinessRead,
    PageProductionReadinessRead,
    ProductionBlocker,
)

REQUIRED_QUALITY_CATEGORIES = (
    "SPEAKER",
    "CHARACTER",
    "OUTFIT",
    "PROP",
    "CONTINUITY",
)
# #164: PRESENCE (cast-compliance) is a sixth inspection category. Historical
# InspectionResult rows predate it and are deliberately NOT retroactively
# gated — a missing PRESENCE row never blocks an old candidate ("历史页面不追
# 溯，新检查才要求"). Any inspection that emits the category must pass it, and
# the inspect handler always requests PRESENCE for new runs, so in practice
# "absent" means "inspected before the category existed".
PRESENCE_QUALITY_CATEGORY = "PRESENCE"
GATED_QUALITY_CATEGORIES = (*REQUIRED_QUALITY_CATEGORIES, PRESENCE_QUALITY_CATEGORY)
PASSING_QUALITY_OUTCOMES = {"MATCH", "PASS", "ACCEPTABLE"}


def _inspection_order():
    return (
        InspectionResult.created_at.desc(),
        # Conflicting results with the same timestamp fail closed.
        case((InspectionResult.outcome.in_(PASSING_QUALITY_OUTCOMES), 1), else_=0),
        InspectionResult.id.desc(),
    )


def latest_inspections_by_category(
    db: Session, candidate_id: str, storyboard_version: int
) -> dict[str, InspectionResult]:
    rows = list(
        db.scalars(
            select(InspectionResult)
            .where(
                InspectionResult.candidate_id == candidate_id,
                InspectionResult.storyboard_version == storyboard_version,
            )
            .order_by(*_inspection_order())
        )
    )
    latest: dict[str, InspectionResult] = {}
    for row in rows:
        if row.category not in latest:
            latest[row.category] = row
    return latest


def _block(
    code: str,
    message: str,
    section: str,
    candidate_id: str | None = None,
) -> ProductionBlocker:
    return ProductionBlocker(
        code=code,
        message=message,
        section=section,
        candidate_id=candidate_id,
    )


def build_page_production_readiness(
    db: Session,
    page: MangaPage,
) -> PageProductionReadinessRead:
    return load_page_production(db, page).readiness


@dataclass(frozen=True)
class PageProduction:
    page: MangaPage
    candidate: PageCandidate | None
    asset: Asset | None
    readiness: PageProductionReadinessRead


def load_page_production(db: Session, page: MangaPage) -> PageProduction:
    candidate = (
        db.get(PageCandidate, page.selected_candidate_id) if page.selected_candidate_id else None
    )
    if candidate is not None and candidate.page_id != page.id:
        candidate = None
    asset = None
    outcomes = {}
    if candidate and candidate.deleted_at is None and candidate.is_selected:
        asset = db.get(Asset, candidate.asset_id) if candidate.asset_id else None
        outcomes = {
            category: row.outcome
            for category, row in latest_inspections_by_category(
                db, candidate.id, page.storyboard_version
            ).items()
        }
    return PageProduction(page, candidate, asset, _page_readiness(page, candidate, asset, outcomes))


def _page_readiness(
    page: MangaPage,
    candidate: PageCandidate | None,
    asset: Asset | None,
    outcomes: dict[str, str],
) -> PageProductionReadinessRead:
    blockers: list[ProductionBlocker] = []
    if not candidate or candidate.deleted_at is not None or not candidate.is_selected:
        blockers.append(
            _block(
                "CANDIDATE_NOT_SELECTED",
                "请先人工校对文字并暂选一张当前页候选",
                "generate",
            )
        )
    else:
        if not asset or asset.deleted_at is not None:
            blockers.append(
                _block(
                    "SELECTED_ASSET_MISSING",
                    "暂选候选的图片素材不存在，请重新生成或改选候选",
                    "generate",
                    candidate.id,
                )
            )
        if page.selected_candidate_ack_version != page.storyboard_version:
            blockers.append(
                _block(
                    "STORYBOARD_VERSION_UNCONFIRMED",
                    "分镜已经变化，请明确沿用旧候选或按当前分镜重新生成",
                    "generate",
                    candidate.id,
                )
            )
        # A failing row blocks for every gated category (including PRESENCE
        # when it exists); only the five original categories are REQUIRED to
        # exist, so legacy five-category candidates stay ready (#164).
        failed = [
            category
            for category in GATED_QUALITY_CATEGORIES
            if category in outcomes and outcomes[category] not in PASSING_QUALITY_OUTCOMES
        ]
        missing = [
            category
            for category in REQUIRED_QUALITY_CATEGORIES
            if category not in outcomes
        ]
        if failed or candidate.status == "NEEDS_REVIEW" or page.continuity_status == "NEEDS_REVIEW":
            blockers.append(
                _block(
                    "QUALITY_REVIEW_REQUIRED",
                    "视觉检查未通过，请修复或重新生成后再次检查",
                    "generate",
                    candidate.id,
                )
            )
        elif (
            missing
            or candidate.status != "INSPECTED"
            or page.continuity_status != "PASSED"
        ):
            blockers.append(
                _block(
                    "QUALITY_INSPECTION_REQUIRED",
                    "暂选候选尚未完成视觉质量检查",
                    "generate",
                    candidate.id,
                )
            )

    ready = not blockers
    if ready:
        state = "READY"
    elif any(item.code == "QUALITY_REVIEW_REQUIRED" for item in blockers):
        state = "NEEDS_REPAIR"
    elif any(item.code == "STORYBOARD_VERSION_UNCONFIRMED" for item in blockers):
        state = "STALE"
    elif blockers[0].code != "CANDIDATE_NOT_SELECTED":
        state = "AWAITING_INSPECTION"
    else:
        state = "AWAITING_SELECTION"

    return PageProductionReadinessRead(
        page_id=page.id,
        state=state,
        ready=ready,
        selected_candidate_id=candidate.id if candidate else None,
        blockers=blockers,
    )


def production_error_detail(readiness: PageProductionReadinessRead) -> dict:
    return {
        "code": "PAGE_NOT_PRODUCTION_READY",
        "message": "页面尚未达到生产通过状态",
        "state": readiness.state,
        "blockers": [item.model_dump(mode="json") for item in readiness.blockers],
    }


def build_chapter_production_readiness(
    db: Session,
    chapter: Chapter,
) -> ChapterProductionReadinessRead:
    states = [entry.readiness for entry in load_chapter_production(db, chapter.id)]
    ready_pages = sum(item.ready for item in states)
    return ChapterProductionReadinessRead(
        chapter_id=chapter.id,
        ready=bool(states) and ready_pages == len(states),
        total_pages=len(states),
        ready_pages=ready_pages,
        pages=states,
    )


def load_chapter_production(db: Session, chapter_id: str) -> list[PageProduction]:
    selection = and_(
        PageCandidate.id == MangaPage.selected_candidate_id,
        PageCandidate.page_id == MangaPage.id,
    )
    rows = db.execute(
        select(MangaPage, PageCandidate, Asset)
        .select_from(MangaPage)
        .outerjoin(PageCandidate, selection)
        .outerjoin(Asset, Asset.id == PageCandidate.asset_id)
        .options(defer(PageCandidate.prompt_snapshot))
        .where(MangaPage.chapter_id == chapter_id)
        .order_by(MangaPage.page_number, MangaPage.revision_no)
    ).all()
    outcomes: dict[tuple[str, int], dict[str, str]] = defaultdict(dict)
    if any(
        candidate and candidate.deleted_at is None and candidate.is_selected
        for _, candidate, _ in rows
    ):
        ranked = (
            select(
                InspectionResult.candidate_id,
                InspectionResult.storyboard_version,
                InspectionResult.category,
                InspectionResult.outcome,
                func.row_number().over(
                    partition_by=(MangaPage.id, InspectionResult.category),
                    order_by=_inspection_order(),
                ).label("rank"),
            )
            .select_from(MangaPage)
            .join(PageCandidate, selection)
            .join(InspectionResult, InspectionResult.candidate_id == PageCandidate.id)
            .where(
                MangaPage.chapter_id == chapter_id,
                PageCandidate.deleted_at.is_(None),
                PageCandidate.is_selected.is_(True),
                InspectionResult.storyboard_version == MangaPage.storyboard_version,
                InspectionResult.category.in_(GATED_QUALITY_CATEGORIES),
            )
            .subquery()
        )
        for candidate_id, version, category, outcome in db.execute(
            select(
                ranked.c.candidate_id,
                ranked.c.storyboard_version,
                ranked.c.category,
                ranked.c.outcome,
            ).where(ranked.c.rank == 1)
        ):
            outcomes[candidate_id, version][category] = outcome
    return [
        PageProduction(
            page,
            candidate,
            asset,
            _page_readiness(
                page,
                candidate,
                asset,
                outcomes.get((page.selected_candidate_id, page.storyboard_version), {}),
            ),
        )
        for page, candidate, asset in rows
    ]
