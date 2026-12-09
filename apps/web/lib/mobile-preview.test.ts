import { describe, expect, it } from "vitest";

import { computeStrip, scaledPageHeight } from "./mobile-preview";

describe("scaledPageHeight", () => {
  it("按宽高比缩放到目标宽度", () => {
    expect(scaledPageHeight(1440, 2160, 1080)).toBe(1620);
    expect(scaledPageHeight(1000, 1000, 750)).toBe(750);
  });

  it("缺尺寸时回退 4:3 占位高", () => {
    expect(scaledPageHeight(null, null, 1080)).toBe(1440);
    expect(scaledPageHeight(0, 100, 1080)).toBe(1440);
  });

  it("与导出使用相同的半像素舍入，且至少保留一像素", () => {
    expect(scaledPageHeight(2000, 5, 1000)).toBe(3);
    expect(scaledPageHeight(4096, 1, 750)).toBe(1);
  });
});

describe("computeStrip", () => {
  it("空条带返回零高度且无切片", () => {
    const strip = computeStrip([], 16, 4096);
    expect(strip.totalHeight).toBe(0);
    expect(strip.slices).toEqual([]);
  });

  it("总高在片高内时只有一片，末页不带尾间距", () => {
    const strip = computeStrip(
      [{ id: "a", heightPx: 1000 }, { id: "b", heightPx: 1000 }],
      16,
      4096,
    );
    expect(strip.totalHeight).toBe(2016);
    expect(strip.slices).toHaveLength(1);
    expect(strip.slices[0]).toMatchObject({ start: 0, end: 2016, oversized: false });
    expect(strip.slices[0].itemIds).toEqual(["a", "b"]);
  });

  it("超出片高时在页间缝切断，边界落在下一条目顶边", () => {
    // 三条 1000px 条目、间距 16、片高 1100：每片只能装一条。
    const strip = computeStrip(
      [{ id: "a", heightPx: 1000 }, { id: "b", heightPx: 1000 }, { id: "c", heightPx: 1000 }],
      16,
      1100,
    );
    // a: [0,1000) gap:[1000,1016) b: [1016,2016) gap:[2016,2032) c:[2032,3032)
    expect(strip.slices).toHaveLength(3);
    expect(strip.slices[0]).toMatchObject({ start: 0, end: 1016 });
    expect(strip.slices[1]).toMatchObject({ start: 1016, end: 2032 });
    expect(strip.slices[2]).toMatchObject({ start: 2032, end: 3032 });
    expect(strip.slices.map((slice) => slice.itemIds)).toEqual([["a"], ["b"], ["c"]]);
  });

  it("尽量装满：能塞下就不切", () => {
    const strip = computeStrip(
      [{ id: "a", heightPx: 500 }, { id: "b", heightPx: 400 }, { id: "c", heightPx: 400 }],
      16,
      1000,
    );
    // a+gap+b = 916 ≤ 1000；c 顶边 932，底边 1332 > 1000 → 在 932 页间缝处切
    expect(strip.slices).toHaveLength(2);
    expect(strip.slices[0].itemIds).toEqual(["a", "b"]);
    expect(strip.slices[1].itemIds).toEqual(["c"]);
  });

  it("单页超过最大片高时按契约 §3-4 等距硬切为独立片", () => {
    const strip = computeStrip(
      [{ id: "a", heightPx: 300 }, { id: "big", heightPx: 5000 }, { id: "c", heightPx: 300 }],
      0,
      1000,
    );
    // a: [0,300)；big: [300,5300) 硬切 5 段各 1000；c: [5300,5600)
    expect(strip.slices).toHaveLength(7);
    const hardCuts = strip.slices.filter((slice) => slice.oversized);
    expect(hardCuts).toHaveLength(5);
    hardCuts.forEach((slice, index) => {
      expect(slice.start).toBe(300 + index * 1000);
      expect(slice.end).toBe(slice.start + 1000);
      expect(slice.itemIds).toEqual(["big"]);
    });
    expect(strip.slices[0]).toMatchObject({ start: 0, end: 300, itemIds: ["a"] });
    expect(strip.slices[6]).toMatchObject({ start: 5300, end: 5600, itemIds: ["c"] });
  });

  it("超长页位于片首时同样正确切分，余段自成尾片", () => {
    const strip = computeStrip([{ id: "big", heightPx: 5300 }], 0, 1000);
    expect(strip.slices).toHaveLength(6);
    expect(strip.slices[0]).toMatchObject({ start: 0, end: 1000, oversized: true });
    expect(strip.slices[5]).toMatchObject({ start: 5000, end: 5300, oversized: true });
  });

  it("连续硬切页和其后的整页保留间距而不会生成空片", () => {
    const strip = computeStrip([
      { id: "a", heightPx: 1100 }, { id: "b", heightPx: 1200 }, { id: "c", heightPx: 1000 },
    ], 16, 1000);
    expect(strip.slices.map(({ start, end, itemIds }) => [start, end, itemIds])).toEqual([
      [0, 1000, ["a"]], [1000, 1100, ["a"]], [1116, 2116, ["b"]],
      [2116, 2316, ["b"]], [2332, 3332, ["c"]],
    ]);
  });
});
