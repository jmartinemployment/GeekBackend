import { z } from "zod";

import { GeekVideoMcpError, redactSecrets } from "./errors.ts";

const GUID_RE = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";
const SLUG_RE = /^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$/;
const HEX_COLOR_RE = /^#[0-9a-fA-F]{6}$/;
const RESOLUTION_RE = /^\d{3,4}x\d{3,4}$/;
const MAX_SCENE_PAD_MS = 60_000;
const MAX_YOUTUBE_TITLE_CHARS = 100;
const MAX_YOUTUBE_DESCRIPTION_BYTES = 5_000;

export const UuidSchema = z.string().regex(GUID_RE, "Must be a valid UUID.");

export const NonEmptyUuidSchema = UuidSchema.refine(
  (value) => value.toLowerCase() !== EMPTY_GUID,
  "UUID cannot be the all-zero empty GUID.",
);

export const IsoTimestampSchema = z
  .string()
  .min(1)
  .refine((value) => !Number.isNaN(Date.parse(value)), "Must be a valid ISO-8601 timestamp.");

export const HexColorSchema = z
  .string()
  .trim()
  .regex(HEX_COLOR_RE, "Must be a 6-digit hex color (e.g. #112233).");

// ----- Domain Vocabularies (mirroring GeekApplication.Models.Video) -----

export const VideoSourceTypeSchema = z.enum([
  "site_page",
  "rag_project",
  "script",
  "uploaded_video",
  "news_article",
]);

export const VideoContentAngleSchema = z.enum([
  "tool_overview",
  "educational",
  "problem",
  "prize",
  "news",
  "software_tutorial",
]);

export const VideoProjectStatusSchema = z.enum([
  "draft",
  "scripting",
  "storyboard_ready",
  "queued",
  "rendering",
  "rendered",
  "failed",
  "demo_preview_only",
]);

export const VideoAspectRatioSchema = z.enum(["16:9", "9:16", "1:1", "4:5"]);

export const VideoVisualPresetSchema = z.enum([
  "logo_intro",
  "mascot_explainer",
  "feature_callout",
  "comparison_card",
  "cta_outro",
  "screen_clip",
]);

export const VideoShortSourceModeSchema = z.enum(["native_scenes", "video_crop"]);

export const VideoShortCropModeSchema = z.enum([
  "native_vertical",
  "center_reframe",
  "branded_split",
]);

export const VideoShortStatusSchema = z.enum([
  "planned",
  "queued",
  "rendering",
  "rendered",
  "source_changed",
  "failed",
]);

export const RenderJobTypeSchema = z.enum([
  "long_form",
  "short_repurpose",
  "re_export",
  "preview_frame",
]);

export const RenderJobStatusSchema = z.enum([
  "queued",
  "claimed",
  "generating_speech",
  "assembling",
  "exporting",
  "uploading",
  "ready",
  "failed",
  "cancelled",
]);

export const YouTubePrivacySchema = z.enum(["public", "unlisted", "private"]);

export const SHORT_DRAFT_PLATFORMS = [
  "linkedin",
  "facebook",
  "instagram",
  "google_business",
] as const;

const SHORT_DRAFT_PLATFORM_SET: ReadonlySet<string> = new Set(SHORT_DRAFT_PLATFORMS);

export const ShortDraftPlatformSchema = z.enum(SHORT_DRAFT_PLATFORMS);

export const VisualImageProviderSchema = z.enum(["openai", "google-imagen", "ideogram"]);

// ----- Upstream Response Schemas -----

export const ThemeTokensSchema = z.object({
  canvasColor: z.string().nullable().optional(),
  accentColor: z.string().nullable().optional(),
  accentHoverColor: z.string().nullable().optional(),
  headingFont: z.string().nullable().optional(),
  bodyFont: z.string().nullable().optional(),
  footerText: z.string().nullable().optional(),
});

export const TenantBrandSchema = z.object({
  workspaceId: UuidSchema,
  slug: z.string().min(1),
  customDomain: z.string().nullable().optional(),
  appName: z.string(),
  logoMediaId: UuidSchema.nullable().optional(),
  faviconMediaId: UuidSchema.nullable().optional(),
  watermarkMediaId: UuidSchema.nullable().optional(),
  themeTokens: ThemeTokensSchema,
  defaultVoiceId: z.string().min(1),
  defaultFps: z.number().int().positive(),
  defaultResolution: z.string().min(1),
  brandAssets: z.record(z.string(), z.string()),
  updatedAt: IsoTimestampSchema,
});

export const VideoToolsPageSchema = z.object({
  ragProjectId: UuidSchema,
  runId: UuidSchema,
  sitePageId: UuidSchema,
  url: z.string().min(1),
  title: z.string(),
  section: z.string(),
  crawledAt: IsoTimestampSchema.nullable().optional(),
});

export const ToolsPagesResponseSchema = z.object({
  pathPrefix: z.string().min(1),
  totalCount: z.number().int().nonnegative(),
  pages: z.array(VideoToolsPageSchema),
});

export const VerifiedNewsArticleSchema = z.object({
  resolvedUrl: z.string(),
  headline: z.string().min(1),
  publisherName: z.string().nullable().optional(),
  datePublished: IsoTimestampSchema.nullable().optional(),
});

export const VerifiedNewsArticlesResponseSchema = z.object({
  topic: z.string().min(1),
  days: z.number().int().min(1).max(30),
  articles: z.array(VerifiedNewsArticleSchema),
});

export const VideoProjectSchema = z.object({
  id: UuidSchema,
  workspaceId: UuidSchema,
  sourceType: VideoSourceTypeSchema,
  ragProjectId: UuidSchema.nullable().optional(),
  sourcePageId: z.string().nullable().optional(),
  sourceUrl: z.string().nullable().optional(),
  sourceTitle: z.string(),
  contentAngle: VideoContentAngleSchema,
  status: VideoProjectStatusSchema,
  version: z.number().int().nonnegative(),
  longFormMediaId: UuidSchema.nullable().optional(),
  thumbnailMediaId: UuidSchema.nullable().optional(),
  durationMs: z.number().int().nonnegative().nullable().optional(),
  localProjectPath: z.string().nullable().optional(),
  youTubeDraftId: UuidSchema.nullable().optional(),
  youTubePostId: UuidSchema.nullable().optional(),
  youTubeUrl: z.string().nullable().optional(),
  createdByUserId: UuidSchema.nullable().optional(),
  createdAt: IsoTimestampSchema,
  updatedAt: IsoTimestampSchema,
});

export const VideoProjectListSchema = z.array(VideoProjectSchema);

export const GuardrailIssueSchema = z.object({
  field: z.string(),
  severity: z.string().min(1),
  code: z.string().min(1),
  message: z.string(),
  ruleId: UuidSchema.nullable().optional(),
  suggestion: z.string().nullable().optional(),
});

export const GuardrailReportSchema = z.object({
  passed: z.boolean(),
  errorCount: z.number().int().nonnegative(),
  warningCount: z.number().int().nonnegative(),
  issues: z.array(GuardrailIssueSchema),
});

export const VideoSceneLayerSchema = z.object({
  kind: z.string().min(1),
  assetSlot: z.string().nullable().optional(),
  mediaId: UuidSchema.nullable().optional(),
  text: z.string().nullable().optional(),
  props: z.unknown().nullable().optional(),
});

export const VideoSceneSchema = z.object({
  sceneId: z.string().min(1),
  chapterTitle: z.string(),
  narrationText: z.string(),
  visualPreset: VideoVisualPresetSchema,
  layers: z.array(VideoSceneLayerSchema).nullable().optional(),
  titleOverlay: z.string().nullable().optional(),
  generatedVisualMediaId: UuidSchema.nullable().optional(),
  shortCandidate: z.boolean().optional(),
  shortHookHint: z.string().nullable().optional(),
  estimatedDurationMs: z.number().int().nonnegative().nullable().optional(),
});

export const VideoStoryboardSchema = z.object({
  id: UuidSchema,
  workspaceId: UuidSchema,
  videoProjectId: UuidSchema,
  title: z.string(),
  description: z.string(),
  tags: z.array(z.string()),
  voiceId: z.string().min(1),
  canvasColor: z.string().min(1),
  aspectRatio: VideoAspectRatioSchema,
  fps: z.number().int().positive(),
  scenes: z.array(VideoSceneSchema),
  guardrailReport: GuardrailReportSchema,
  version: z.number().int().nonnegative(),
  updatedAt: IsoTimestampSchema,
});

export const VideoShortSchema = z.object({
  id: UuidSchema,
  workspaceId: UuidSchema,
  videoProjectId: UuidSchema,
  title: z.string(),
  hookText: z.string(),
  sourceMode: VideoShortSourceModeSchema,
  sceneIds: z.array(z.string()),
  startMs: z.number().int().nonnegative().nullable().optional(),
  endMs: z.number().int().nonnegative().nullable().optional(),
  cropMode: VideoShortCropModeSchema,
  captionStyle: z.string(),
  ctaText: z.string().nullable().optional(),
  localProjectPath: z.string().nullable().optional(),
  outputMediaId: UuidSchema.nullable().optional(),
  thumbnailMediaId: UuidSchema.nullable().optional(),
  status: VideoShortStatusSchema,
  createdAt: IsoTimestampSchema,
  updatedAt: IsoTimestampSchema,
});

export const VideoShortListSchema = z.array(VideoShortSchema);

export const PlannedShortsResultSchema = z.object({
  projectId: UuidSchema,
  aspectRatio: VideoAspectRatioSchema,
  scenePadMs: z.number().int().nonnegative(),
  shorts: VideoShortListSchema,
});

export const RenderSpecSchema = z.object({
  jobId: UuidSchema,
  workspaceId: UuidSchema,
  videoProjectId: UuidSchema,
  videoShortId: UuidSchema.nullable().optional(),
  jobType: RenderJobTypeSchema,
  voiceId: z.string().min(1),
  canvasColor: z.string().min(1),
  aspectRatio: VideoAspectRatioSchema,
  fps: z.number().int().positive(),
  resolution: z.string().min(1),
  scenePadMs: z.number().int().nonnegative(),
  scenes: z.array(VideoSceneSchema).nullable().optional(),
  brandAssets: z.record(z.string(), z.string()).nullable().optional(),
  captionStyle: z.string().nullable().optional(),
  ctaText: z.string().nullable().optional(),
  hookText: z.string().nullable().optional(),
  localProjectPath: z.string().nullable().optional(),
  sourceMediaId: UuidSchema.nullable().optional(),
  startMs: z.number().int().nonnegative().nullable().optional(),
  endMs: z.number().int().nonnegative().nullable().optional(),
  cropMode: z.string().nullable().optional(),
  appName: z.string().nullable().optional(),
  logoMediaId: UuidSchema.nullable().optional(),
  watermarkMediaId: UuidSchema.nullable().optional(),
});

export const RenderJobSchema = z.object({
  id: UuidSchema,
  workspaceId: UuidSchema,
  videoProjectId: UuidSchema,
  videoShortId: UuidSchema.nullable().optional(),
  jobType: RenderJobTypeSchema,
  renderSpec: RenderSpecSchema,
  status: RenderJobStatusSchema,
  progressPct: z.number().int().min(0).max(100),
  workerId: z.string().nullable().optional(),
  leaseExpiresAt: IsoTimestampSchema.nullable().optional(),
  localProjectPath: z.string().nullable().optional(),
  outputMediaId: UuidSchema.nullable().optional(),
  thumbnailMediaId: UuidSchema.nullable().optional(),
  errorMessage: z.string().nullable().optional(),
  createdAt: IsoTimestampSchema,
  updatedAt: IsoTimestampSchema,
  completedAt: IsoTimestampSchema.nullable().optional(),
});

export const VideoDraftSchema = z.object({
  id: UuidSchema,
  workspaceId: UuidSchema,
  runId: UuidSchema.nullable().optional(),
  method: z.string(),
  platform: z.string().min(1),
  postType: z.string().min(1),
  title: z.string().nullable().optional(),
  bodyText: z.string(),
  mediaId: UuidSchema.nullable().optional(),
  carouselSlides: z.unknown().nullable().optional(),
  hashtags: z.unknown().nullable().optional(),
  createdAt: IsoTimestampSchema,
  updatedAt: IsoTimestampSchema,
  linkUrl: z.string().nullable().optional(),
  graphic: z.unknown().nullable().optional(),
  pictureMediaId: UuidSchema.nullable().optional(),
  reviewState: z.string().optional(),
  reviewedAt: IsoTimestampSchema.nullable().optional(),
  plannedFor: z.string().nullable().optional(),
  postKind: z.string().nullable().optional(),
  campaign: z.string().nullable().optional(),
  variant: z.string().nullable().optional(),
  callout: z.string().nullable().optional(),
  tool: z.string().nullable().optional(),
  useCase: z.string().nullable().optional(),
  plannedAt: IsoTimestampSchema.nullable().optional(),
  publishState: z.string().nullable().optional(),
  publishAt: IsoTimestampSchema.nullable().optional(),
  postId: UuidSchema.nullable().optional(),
  publishNote: z.string().nullable().optional(),
  writtenFor: z.string().nullable().optional(),
  validationReport: z.unknown().nullable().optional(),
  validationContentHash: z.string().nullable().optional(),
  carouselSpecJson: z.unknown().nullable().optional(),
  renderPreflightJson: z.unknown().nullable().optional(),
  sourceVideoProjectId: UuidSchema.nullable().optional(),
  awaitingYouTubeUrl: z.boolean().optional(),
});

export const VideoDraftListSchema = z.array(VideoDraftSchema);

export const GeneratedSceneVisualSchema = z.object({
  projectId: UuidSchema,
  sceneId: z.string().min(1),
  mediaId: UuidSchema,
  contentType: z.string().min(1),
  provider: z.string().min(1),
  storyboardVersion: z.number().int().nonnegative(),
  updatedAt: IsoTimestampSchema,
});

export const GeneratedThumbnailSchema = z.object({
  projectId: UuidSchema,
  thumbnailMediaId: UuidSchema,
  contentType: z.string().min(1),
  provider: z.string().min(1),
  projectVersion: z.number().int().nonnegative(),
  updatedAt: IsoTimestampSchema,
});

// ----- Strict Tool Input Schemas -----

export const EmptyToolInputSchema = z.strictObject({});

export const ThemeTokensInputSchema = z.strictObject({
  canvasColor: HexColorSchema.nullable().optional(),
  accentColor: HexColorSchema.nullable().optional(),
  accentHoverColor: HexColorSchema.nullable().optional(),
  headingFont: z.string().trim().min(1).max(120).nullable().optional(),
  bodyFont: z.string().trim().min(1).max(120).nullable().optional(),
  footerText: z.string().trim().max(300).nullable().optional(),
});

export const UpdateBrandKitInputSchema = z.strictObject({
  slug: z
    .string()
    .trim()
    .min(2)
    .max(42)
    .regex(SLUG_RE, "Slug must be 2 to 42 lowercase alphanumeric characters or hyphens, not starting or ending with a hyphen."),
  appName: z.string().trim().min(1).max(200),
  customDomain: z.string().trim().min(1).max(253).nullable().optional(),
  logoMediaId: NonEmptyUuidSchema.nullable().optional(),
  faviconMediaId: NonEmptyUuidSchema.nullable().optional(),
  watermarkMediaId: NonEmptyUuidSchema.nullable().optional(),
  themeTokens: ThemeTokensInputSchema.nullable().optional(),
  defaultVoiceId: z.string().trim().min(1).max(100).nullable().optional(),
  defaultFps: z.number().int().min(1).max(120).nullable().optional(),
  defaultResolution: z
    .string()
    .trim()
    .regex(RESOLUTION_RE, "Resolution must be formatted as WIDTHxHEIGHT (e.g. 1920x1080).")
    .nullable()
    .optional(),
  brandAssets: z.record(z.string().min(1), z.string()).nullable().optional(),
});

export const ListToolsPagesInputSchema = z.strictObject({
  pathPrefix: z.string().trim().max(200).optional(),
  ragProjectId: NonEmptyUuidSchema.optional(),
  search: z.string().trim().max(200).optional(),
});

export const ListNewsArticlesInputSchema = z.strictObject({
  topic: z.string().trim().min(1).max(100).optional(),
  days: z.number().int().min(1).max(30).optional(),
});

export const HttpUrlSchema = z
  .string()
  .trim()
  .max(2000)
  .refine((value) => {
    try {
      const parsed = new URL(value);
      return parsed.protocol === "https:" || parsed.protocol === "http:";
    } catch {
      return false;
    }
  }, "Must be a valid http or https URL.");

export const CreateProjectInputSchema = z.strictObject({
  sourceType: VideoSourceTypeSchema,
  sourceTitle: z.string().trim().min(1).max(300),
  contentAngle: VideoContentAngleSchema.optional(),
  ragProjectId: NonEmptyUuidSchema.nullable().optional(),
  sourcePageId: z.string().trim().min(1).max(200).nullable().optional(),
  sourceUrl: HttpUrlSchema.nullable().optional(),
  longFormMediaId: NonEmptyUuidSchema.nullable().optional(),
  durationMs: z.number().int().nonnegative().nullable().optional(),
});

export const ProjectIdInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
});

export const TranscriptChapterInputSchema = z
  .strictObject({
    startMs: z.number().int().nonnegative(),
    endMs: z.number().int().positive(),
    title: z.string().trim().max(300).nullable().optional(),
    text: z.string().trim().max(10_000).nullable().optional(),
  })
  .refine((chapter) => chapter.endMs > chapter.startMs, "Chapter endMs must be greater than startMs.");

export const GenerateStoryboardInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
  scriptText: z.string().trim().min(1).max(25_000).optional(),
  newsHeadline: z.string().trim().min(1).max(500).optional(),
  newsPublisher: z.string().trim().min(1).max(200).optional(),
  newsUrl: HttpUrlSchema.optional(),
  newsPublishedAt: IsoTimestampSchema.optional(),
  transcriptText: z.string().trim().min(1).max(25_000).optional(),
  chapters: z.array(TranscriptChapterInputSchema).min(1).max(100).optional(),
});

export const VideoSceneLayerInputSchema = z.strictObject({
  kind: z.string().trim().min(1).max(100),
  assetSlot: z.string().trim().min(1).max(100).nullable().optional(),
  mediaId: NonEmptyUuidSchema.nullable().optional(),
  text: z.string().max(4_000).nullable().optional(),
  props: z.unknown().nullable().optional(),
});

export const VideoSceneInputSchema = z.strictObject({
  sceneId: z.string().trim().min(1).max(100),
  chapterTitle: z.string().trim().max(300),
  narrationText: z.string().max(10_000),
  visualPreset: VideoVisualPresetSchema,
  layers: z.array(VideoSceneLayerInputSchema).nullable().optional(),
  titleOverlay: z.string().max(300).nullable().optional(),
  generatedVisualMediaId: NonEmptyUuidSchema.nullable().optional(),
  shortCandidate: z.boolean().optional(),
  shortHookHint: z.string().max(300).nullable().optional(),
  estimatedDurationMs: z.number().int().nonnegative().nullable().optional(),
});

export const UpdateStoryboardInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
  expectedVersion: z.number().int().nonnegative(),
  title: z.string().trim().min(1).max(300),
  description: z.string(),
  tags: z.array(z.string()).optional(),
  voiceId: z.string().trim().min(1).max(100).optional(),
  canvasColor: HexColorSchema.optional(),
  aspectRatio: VideoAspectRatioSchema.optional(),
  fps: z.number().int().min(1).max(120).optional(),
  scenes: z.array(VideoSceneInputSchema).optional(),
  projectStatus: VideoProjectStatusSchema.optional(),
});

export const RenderLongFormInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
  scenePadMs: z.number().int().min(0).max(MAX_SCENE_PAD_MS).optional(),
});

export const PlanShortsInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
  sceneGroups: z.array(z.array(z.string().trim().min(1)).min(1)).min(1).optional(),
  captionStyle: z.string().trim().min(1).max(100).optional(),
  ctaText: z.string().trim().max(500).nullable().optional(),
  replaceExistingPlanned: z.boolean().optional(),
  cropMode: VideoShortCropModeSchema.optional(),
});

export const RenderShortInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
  shortId: NonEmptyUuidSchema,
  scenePadMs: z.number().int().min(0).max(MAX_SCENE_PAD_MS).optional(),
});

export const CreateYouTubeDraftInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
  privacy: YouTubePrivacySchema,
  madeForKids: z.boolean(),
  alteredContent: z.boolean(),
  title: z
    .string()
    .trim()
    .min(1)
    .refine(
      (value) => [...value].length <= MAX_YOUTUBE_TITLE_CHARS,
      `YouTube title cannot exceed ${MAX_YOUTUBE_TITLE_CHARS} characters.`,
    )
    .refine((value) => !/[<>]/.test(value), "YouTube title cannot contain < or >.")
    .optional(),
  description: z
    .string()
    .trim()
    .refine((value) => !/[<>]/.test(value), "YouTube description cannot contain < or >.")
    .refine(
      (value) => Buffer.byteLength(value, "utf8") <= MAX_YOUTUBE_DESCRIPTION_BYTES,
      `YouTube description cannot exceed ${MAX_YOUTUBE_DESCRIPTION_BYTES} UTF-8 bytes.`,
    )
    .optional(),
  tags: z.array(z.string().trim().min(1)).optional(),
  thumbnailMediaId: NonEmptyUuidSchema.optional(),
});

export const CreateShortDraftsInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
  shortId: NonEmptyUuidSchema,
  platforms: z.array(ShortDraftPlatformSchema).min(1).optional(),
  ctaText: z.string().trim().max(500).optional(),
  captions: z
    .record(z.string(), z.string().trim().min(1))
    .refine(
      (record) => Object.keys(record).every((key) => SHORT_DRAFT_PLATFORM_SET.has(key)),
      "Caption keys must be supported platforms: linkedin, facebook, instagram, google_business.",
    )
    .optional(),
});

export const JobIdInputSchema = z.strictObject({
  jobId: NonEmptyUuidSchema,
});

export const GenerateSceneVisualInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
  sceneId: z.string().trim().min(1).max(100),
  prompt: z.string().trim().max(4_000).optional(),
  overlayTitle: z.string().trim().max(200).optional(),
  overlaySubtitle: z.string().trim().max(300).optional(),
  provider: VisualImageProviderSchema.optional(),
  useMascotReference: z.boolean().optional(),
  referenceMediaId: NonEmptyUuidSchema.optional(),
});

export const GenerateThumbnailInputSchema = z.strictObject({
  projectId: NonEmptyUuidSchema,
  prompt: z.string().trim().max(4_000).optional(),
  overlayTitle: z.string().trim().max(200).optional(),
  overlaySubtitle: z.string().trim().max(300).optional(),
  provider: VisualImageProviderSchema.optional(),
  useMascotReference: z.boolean().optional(),
  referenceMediaId: NonEmptyUuidSchema.optional(),
});

export const DemoStatusSchema = z.object({
  isDemo: z.boolean(),
  dailyStoryboardLimit: z.number().int().nonnegative(),
  remainingStoryboardsToday: z.number().int().nonnegative(),
  sampleProjectId: UuidSchema.nullable(),
  sampleLongFormMediaId: UuidSchema.nullable(),
  sampleShortMediaId: UuidSchema.nullable(),
  sampleThumbnailMediaId: UuidSchema.nullable(),
});

// ----- Parsing Helpers -----

export function parseUuidParam(raw: unknown, paramName: string): string {
  const value = typeof raw === "string" ? raw.trim() : "";
  const parsed = NonEmptyUuidSchema.safeParse(value);
  if (!parsed.success) {
    throw new GeekVideoMcpError(
      400,
      "invalid_request",
      `Resource parameter '${paramName}' must be a valid non-empty UUID.`,
    );
  }
  return parsed.data;
}

export function parseUpstreamResponse<T>(schema: z.ZodType<T>, raw: unknown, label: string): T {
  const parsed = schema.safeParse(raw);
  if (!parsed.success) {
    const issues = parsed.error.issues.slice(0, 10).map((issue) => ({
      path: issue.path.map(String).join("."),
      code: issue.code,
      message: redactSecrets(issue.message),
    }));
    throw new GeekVideoMcpError(
      502,
      "invalid_upstream_response",
      `GeekAPI returned an invalid ${label} payload.`,
      { issues },
    );
  }
  return parsed.data;
}
