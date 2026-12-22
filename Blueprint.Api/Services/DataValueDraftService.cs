// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using AngleSharp.Css.Dom;
using Ganss.Xss;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Options;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Blueprint.Api.Services
{
    public interface IDataValueDraftService
    {
        /// <summary>Asks the model for one field of an inject, written from the rest of the MSEL. Nothing is saved.</summary>
        Task<DataValueDraftResult> DraftAsync(Guid mselId, DataValueDraftRequest request, bool hasSystemPermission, CancellationToken ct);
    }

    public class DataValueDraftService : IDataValueDraftService
    {
        private const string ToolName = "submit_field_value";
        // how much of the MSEL goes into the prompt
        private const int EarlierInjects = 25;
        private const int LaterInjects = 10;
        private const int ValueLength = 2000;
        private const int ExcerptLength = 400;
        // the most of a field's own value an edit of it reads, pictures not counted; a longer one is refused, not cut, since
        // an edit of a cut value would come back without the rest. The answer is the whole value again, so this is about
        // 10,000 tokens out, inside even a 16,000-token model's output
        public const int MaxEditedLength = 32000;
        private readonly BlueprintContext _context;
        private readonly IAiModelClient _aiModelClient;
        private readonly IAiImageClient _aiImageClient;
        private readonly AiOptions _aiOptions;
        private readonly ClaimsPrincipal _user;
        private readonly ILogger<DataValueDraftService> _logger;

        private const string SystemPrompt =
@"You write one field of one inject in a Master Scenario Event List (MSEL) for a Crucible cyber exercise in Blueprint.
A MSEL is organized as Move > Group > Inject. Many injects are pushed to Gallery as articles that participants read: news stories, social posts, emails, phone calls, intel and situation reports, orders.
Write for an exercise planner who reviews the text before anything reaches participants.
Rules:
- Stay consistent with the scenario, the moves and the injects before this one: the same organizations, people, places, times and numbers. Do not reveal anything participants should only learn from a later inject.
- Write in the voice of the inject's source (a reporter, an official, an attacker's ransom note, a help desk ticket) and address it to its recipients.
- Use fictional organizations, people, domains and IP addresses (RFC 5737 / RFC 1918 ranges, example.com style domains). Never use real personal data.
- Describe adversary activity at the level a defender would observe it. Never include working exploit code, malware, or real credentials.
- Put any assumption you had to make, or conflict you found, in notes, not in the value.
Answer only by calling the tool.";

        private readonly IAiUsageContext _usage;

        public DataValueDraftService(BlueprintContext context, IAiModelClient aiModelClient, IAiImageClient aiImageClient, AiOptions aiOptions, IPrincipal user, ILogger<DataValueDraftService> logger, IAiUsageContext usage)
        {
            _usage = usage;
            _context = context;
            _aiModelClient = aiModelClient;
            _aiImageClient = aiImageClient;
            _aiOptions = aiOptions;
            _user = user as ClaimsPrincipal;
            _logger = logger;
        }

        public async Task<DataValueDraftResult> DraftAsync(Guid mselId, DataValueDraftRequest request, bool hasSystemPermission, CancellationToken ct)
        {
            if (!_aiOptions.Enabled)
                throw new InvalidOperationException("AI drafting is not enabled on this server.");

            // the same roles that may save the inject may have it written
            var userId = _user.GetId();
            if (!hasSystemPermission &&
                !await MselOwnerRequirement.IsMet(userId, mselId, _context) &&
                !await MselApproverRequirement.IsMet(userId, mselId, _context) &&
                !await MselEditorRequirement.IsMet(userId, mselId, _context))
                throw new ForbiddenException();

            var msel = await _context.Msels
                .AsNoTracking()
                .Include(m => m.DataFields)
                .Include(m => m.Moves)
                .Include(m => m.Teams)
                .Include(m => m.Organizations)
                .AsSplitQuery()
                .SingleOrDefaultAsync(m => m.Id == mselId, ct);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>("MSEL not found with ID=" + mselId);
            var field = msel.DataFields.SingleOrDefault(f => f.Id == request.DataFieldId);
            if (field == null)
                throw new EntityNotFoundException<DataFieldEntity>("The field is not one of this MSEL's.");
            if (!CanDraft(field))
                throw new ArgumentException($"{field.Name} is not a text field.");
            var current = request.Values?.GetValueOrDefault(field.Id);
            if (request.Action != DataValueDraftAction.Draft && string.IsNullOrWhiteSpace(StripHtml(current)))
                throw new ArgumentException($"{field.Name} is empty, so there is nothing to {request.Action.ToString().ToLower()}. Draft it instead.");

            var others = await _context.ScenarioEvents
                .AsNoTracking()
                .Where(e => e.MselId == mselId && e.Id != request.ScenarioEventId)
                .Include(e => e.DataValues)
                .OrderBy(e => e.DeltaSeconds).ThenBy(e => e.GroupOrder)
                .ToListAsync(ct);

            // embedded pictures are base64 the model can't read and mustn't retype, so it sees a marker for each, and the
            // pictures go back where the markers come back
            // only an Html field holds pictures; a plain-text one is sent as typed
            var (marked, images) = field.DataType == DataFieldType.Html ? MarkImages(current) : (current, new List<string>());
            var prompt = BuildPrompt(msel, field, request, others, marked, images.Count);
            // a Gallery article's body is the whole document, laid out for its source type
            var isArticle = ArticleFields.Body(msel)?.Id == field.Id;
            _usage.Use("value", mselId);
            // an article gets a news photo where it calls for one, as a drafted article does
            var photos = isArticle && _aiImageClient.IsConfigured;
            var system = isArticle
                ? SystemPrompt + "\n\nThis field is the body of a Gallery article. Write it as the full document:\n\n" + ArticleDraftService.SystemPrompt
                : SystemPrompt;
            if (photos)
                system += "\n\n" + ArticleDraftService.PhotoRules;
            var schema = BuildSchema(field);
            if (photos)
                ((JsonObject)schema["properties"])["photo"] = ArticleDraftService.PhotoProperty();
            var input = await _aiModelClient.InvokeToolAsync(system, prompt, ToolName,
                $"Submit the new value of {field.Name} for the planner to review.", schema, ct);
            var result = input.Deserialize<DataValueDraftResult>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new DataValueDraftResult();
            result.Notes = (result.Notes ?? new List<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            var keepAll = request.Action != DataValueDraftAction.Draft;
            if (isArticle)
            {
                // an article's sanitizer keeps pictures, so they go back first and are checked with the rest
                result.Value = RestoreImages(result.Value, images, result.Notes, keepAll);
                result.Value = GalleryArticleHtml.Prepare(result.Value, result.Notes, GalleryArticleHtml.ArticleWidth);
            }
            else if (field.DataType == DataFieldType.Html)
            {
                // any other field's sanitizer allows no pictures, so the model's answer is cleaned with its markers in it,
                // and the field's own pictures go back after, as only their source and description
                var safe = SafeImages(images);
                var unsafeCount = safe.Count(i => i == null);
                if (unsafeCount > 0)
                    result.Notes.Add(unsafeCount == 1
                        ? "Removed a picture that is not embedded or an https link."
                        : $"Removed {unsafeCount} pictures that are not embedded or https links.");
                result.Value = RestoreImages(CleanHtml(result.Value), safe, result.Notes, keepAll);
            }
            else
                result.Value = _imageMarker.Replace(result.Value ?? "", "").Trim();
            if (string.IsNullOrWhiteSpace(StripHtml(result.Value)))
                throw new InvalidOperationException("The model returned an empty value. Try again or add an instruction.");
            if (photos)
                result.Value = await ArticleDraftService.PlacePhotoAsync(_aiImageClient, _logger, result.Value, input, result.Notes, ct);
            if (isArticle)
                result.Value = ArticleMarkings.Apply(result.Value, msel.ArticleMarking, msel.ArticleMarkingText, msel.Name);
            return result;
        }

        public static bool CanDraft(DataFieldEntity field) =>
            !field.IsChosenFromList && (field.DataType == DataFieldType.Html || field.DataType == DataFieldType.String);

        private static JsonObject BuildSchema(DataFieldEntity field) => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["value"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = MselDraftRules.Describe(field)
                },
                ["notes"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "Assumptions the planner should check, and conflicts with the scenario or other injects",
                    ["items"] = new JsonObject { ["type"] = "string" }
                }
            },
            ["required"] = new JsonArray("value")
        };

        public static string BuildPrompt(MselEntity msel, DataFieldEntity field, DataValueDraftRequest request, List<ScenarioEventEntity> others,
            string current, int imageCount)
        {
            var fields = msel.DataFields.ToDictionary(f => f.Id);
            var sb = new StringBuilder();
            sb.AppendLine($"Exercise: {msel.Name}");
            if (!string.IsNullOrWhiteSpace(msel.Description))
                sb.AppendLine($"Scenario: {Excerpt(msel.Description, ValueLength)}");
            if (msel.Teams.Any())
                sb.AppendLine($"Participant teams: {string.Join("; ", msel.Teams.OrderBy(t => t.ShortName).Select(t => $"{t.ShortName} ({t.Name})"))}");
            if (msel.Organizations.Any())
                sb.AppendLine($"Organizations: {string.Join("; ", msel.Organizations.OrderBy(o => o.ShortName).Select(o => $"{o.ShortName} ({o.Name})"))}");

            var moves = msel.Moves.OrderBy(m => m.DeltaSeconds).ThenBy(m => m.MoveNumber).ToList();
            if (moves.Any())
            {
                sb.AppendLine();
                sb.AppendLine("Moves:");
                foreach (var move in moves)
                {
                    sb.Append($"- Move {move.MoveNumber} at {Clock(move.DeltaSeconds)}: {move.Description}");
                    if (!string.IsNullOrWhiteSpace(move.SituationDescription))
                        sb.Append($". Situation: {Excerpt(move.SituationDescription, ExcerptLength)}");
                    sb.AppendLine();
                }
            }

            var earlier = others.Where(e => e.DeltaSeconds <= request.DeltaSeconds).TakeLast(EarlierInjects).ToList();
            var later = others.Where(e => e.DeltaSeconds > request.DeltaSeconds).Take(LaterInjects).ToList();
            if (earlier.Any())
            {
                sb.AppendLine();
                sb.AppendLine("Injects before this one, oldest first:");
                foreach (var e in earlier)
                    sb.AppendLine($"- {Clock(e.DeltaSeconds)} {Summarize(e.DataValues.ToDictionary(v => v.DataFieldId, v => v.Value), fields, field.Id, true)}");
            }
            if (later.Any())
            {
                sb.AppendLine();
                sb.AppendLine("Injects after this one (do not give them away):");
                foreach (var e in later)
                    sb.AppendLine($"- {Clock(e.DeltaSeconds)} {Summarize(e.DataValues.ToDictionary(v => v.DataFieldId, v => v.Value), fields, field.Id, false)}");
            }

            sb.AppendLine();
            sb.AppendLine($"This inject, delivered at {Clock(request.DeltaSeconds)}:");
            foreach (var other in msel.DataFields.OrderBy(f => f.DisplayOrder))
            {
                var value = StripHtml(request.Values?.GetValueOrDefault(other.Id));
                if (other.Id == field.Id || string.IsNullOrWhiteSpace(value))
                    continue;
                sb.AppendLine($"- {Label(other)}: {Excerpt(value, ValueLength)}");
            }

            sb.AppendLine();
            sb.AppendLine($"Field to write: {Label(field)}");
            // a rewrite, check, shortening or expansion returns the whole value, so it reads the whole value
            var edits = request.Action is DataValueDraftAction.Rewrite or DataValueDraftAction.Consistent or DataValueDraftAction.Shorten or DataValueDraftAction.Expand;
            if (!string.IsNullOrWhiteSpace(StripHtml(current)))
            {
                if (edits && current.Length > MaxEditedLength)
                    throw new BadRequestException($"{Label(field)} is too long to edit with AI ({current.Length:N0} characters, not counting pictures; the most is {MaxEditedLength:N0}). Shorten it or split it first.");
                sb.AppendLine("Its current value:");
                sb.AppendLine(edits ? current.Trim() : Excerpt(current, ValueLength * 2));
                if (imageCount > 0)
                    sb.AppendLine(edits
                        ? "Each [[IMAGE n]] in it stands for a picture. Keep each one exactly once, where it belongs, and add no others."
                        : "Each [[IMAGE n]] in it stands for a picture.");
            }
            sb.AppendLine(request.Action switch
            {
                DataValueDraftAction.Rewrite => string.IsNullOrWhiteSpace(request.Style)
                    ? "Rewrite it, keeping its facts."
                    : $"Rewrite it as {StyleName(request.Style)}, keeping its facts.",
                DataValueDraftAction.Consistent => "Keep it as written, except fix anything that conflicts with the scenario, the moves or the earlier injects. List each fix in notes.",
                DataValueDraftAction.Shorten => "Make it about half as long, keeping what participants need to act on.",
                DataValueDraftAction.Expand => "Add realistic detail participants can act on, without changing its facts.",
                _ => "Write it from the inject's other values and the scenario."
            });
            if (!string.IsNullOrWhiteSpace(request.Instruction))
            {
                sb.AppendLine("The planner adds:");
                sb.AppendLine(request.Instruction.Trim());
            }
            return sb.ToString();
        }

        private static readonly AngleSharp.Html.Parser.HtmlParser _parser = new();
        private static readonly Regex _imageMarker = new(@"\[\[IMAGE (\d+)\]\]");
        // a marker in one of these places nothing: the sanitizers remove the element with everything in it
        private static readonly HashSet<string> _galleryDroppedWithContent = new(GalleryArticleHtml.DroppedWithContent, StringComparer.OrdinalIgnoreCase);
        private static readonly Regex _imageSize = new(@"^\d{1,4}$");
        private static readonly Regex _imageSource = new(@"^(data:image/(png|jpe?g|gif|webp|svg\+xml)[;,]|https://)", RegexOptions.IgnoreCase);

        /// <summary>The value with each picture swapped for [[IMAGE n]], and the pictures, first as 1</summary>
        public static (string Marked, List<string> Images) MarkImages(string html)
        {
            var images = new List<string>();
            if (string.IsNullOrWhiteSpace(html) || html.IndexOf("<img", StringComparison.OrdinalIgnoreCase) < 0)
                return (html, images);
            var body = _parser.ParseDocument($"<body>{html}</body>").Body;
            foreach (var image in body.QuerySelectorAll("img").ToList())
            {
                images.Add(image.OuterHtml);
                image.Replace(body.Owner.CreateTextNode($"[[IMAGE {images.Count}]]"));
            }
            return (body.InnerHtml, images);
        }

        /// <summary>
        /// Each picture as only its source, description and plain-number size, for a field whose sanitizer allows no pictures, so they go
        /// back after it runs: null for one whose source is not an embedded picture or an https link, which goes.
        /// </summary>
        public static List<string> SafeImages(List<string> images)
        {
            var document = _parser.ParseDocument("");
            return images.Select(html =>
            {
                var original = _parser.ParseDocument($"<body>{html}</body>").Body.QuerySelector("img");
                var src = original?.GetAttribute("src")?.Trim() ?? "";
                if (!_imageSource.IsMatch(src))
                    return null;
                var image = document.CreateElement("img");
                image.SetAttribute("src", src);
                image.SetAttribute("alt", original.GetAttribute("alt") ?? "");
                // the size the planner gave it in the editor, when it is a plain number
                foreach (var size in new[] { "width", "height" })
                    if (_imageSize.IsMatch(original.GetAttribute(size) ?? ""))
                        image.SetAttribute(size, original.GetAttribute(size));
                return image.OuterHtml;
            }).ToList();
        }

        /// <summary>
        /// Puts each picture back at its marker. With keepAll, as for an edit, a picture whose marker the model left out
        /// goes at the end, inside the paper when the document is on paper, so an edit never loses one; a fresh draft keeps
        /// only those it placed. A marker the model made up or repeated goes, and so does one where the picture would not
        /// survive: in a comment, an attribute, or an element the sanitizers remove with its content. A null picture
        /// (see <see cref="SafeImages"/>) is dropped wherever its marker is.
        /// </summary>
        public static string RestoreImages(string html, List<string> images, List<string> notes, bool keepAll)
        {
            if (string.IsNullOrEmpty(html))
                return html;
            // with no pictures there is nothing to place, and a plain-text value isn't run through the HTML parser
            if (images.Count == 0)
                return _imageMarker.Replace(html, "");
            var placed = new HashSet<int>();
            var body = _parser.ParseDocument($"<body>{html}</body>").Body;
            var token = $"img{Guid.NewGuid():N}x";
            foreach (var text in ShownText(body))
                text.Data = _imageMarker.Replace(text.Data, m =>
                    int.TryParse(m.Groups[1].Value, out var n) && n >= 1 && n <= images.Count && placed.Add(n) ? $"{token}{n}x" : "");
            var missing = Enumerable.Range(1, images.Count).Where(n => !placed.Contains(n) && images[n - 1] != null).ToList();
            if (keepAll && missing.Any())
            {
                var end = GalleryArticleHtml.Ink(body) ?? body;
                foreach (var n in missing)
                {
                    var paragraph = body.Owner.CreateElement("p");
                    paragraph.TextContent = $"{token}{n}x";
                    end.AppendChild(paragraph);
                    placed.Add(n);
                }
                notes.Add(missing.Count == 1
                    ? "The model left out a picture, so it was put back at the end."
                    : $"The model left out {missing.Count} pictures, so they were put back at the end.");
            }
            html = _imageMarker.Replace(body.InnerHtml, "");
            foreach (var n in placed)
                html = html.Replace($"{token}{n}x", images[n - 1] ?? "");
            return html;
        }

        // the text nodes under a node, in document order, leaving out those in an element the sanitizers remove whole
        private static List<AngleSharp.Dom.IText> ShownText(AngleSharp.Dom.INode node)
        {
            var texts = new List<AngleSharp.Dom.IText>();
            foreach (var child in node.ChildNodes)
            {
                if (child is AngleSharp.Dom.IText text)
                    texts.Add(text);
                else if (child is AngleSharp.Dom.IElement element && !_galleryDroppedWithContent.Contains(element.LocalName))
                    texts.AddRange(ShownText(element));
            }
            return texts;
        }

        // a Gallery source type, as the kind of text it is
        private static string StyleName(string style) =>
            Enum.TryParse<GallerySourceType>(style, true, out var sourceType) ? sourceType switch
            {
                GallerySourceType.News => "a news article",
                GallerySourceType.Social => "a social media post",
                GallerySourceType.Email => "an email",
                GallerySourceType.Phone => "a phone call transcript",
                GallerySourceType.Intel => "an intelligence report",
                GallerySourceType.Reporting => "a situation report",
                GallerySourceType.Orders => "orders",
                _ => style
            } : style.Trim();

        // one line per inject: the fields that name it, and an excerpt of the field being written
        private static string Summarize(Dictionary<Guid, string> values, Dictionary<Guid, DataFieldEntity> fields, Guid fieldId, bool withExcerpt)
        {
            var parts = new List<string>();
            foreach (var (id, raw) in values)
            {
                if (!fields.TryGetValue(id, out var f))
                    continue;
                var value = StripHtml(raw);
                if (string.IsNullOrWhiteSpace(value))
                    continue;
                if (id == fieldId)
                {
                    if (withExcerpt)
                        parts.Add($"{f.Name}: {Excerpt(value, ExcerptLength)}");
                }
                else if (IsIdentifying(f))
                    parts.Add($"{f.Name}: {Excerpt(value, 160)}");
            }
            return string.Join(" | ", parts);
        }

        private static bool IsIdentifying(DataFieldEntity f) =>
            f.GalleryArticleParameter is "Name" or "Summary" or "SourceType" or "SourceName" or "FromOrg" or "ToOrg" ||
            f.DataType is DataFieldType.TeamsMultiple or DataFieldType.Team or DataFieldType.Organization or DataFieldType.SourceType ||
            f.Name.Trim().ToLower() is "title" or "name" or "subject" or "summary" or "from" or "to";

        private static string Label(DataFieldEntity f) =>
            string.IsNullOrWhiteSpace(f.GalleryArticleParameter) ? f.Name : $"{f.Name} (Gallery article {f.GalleryArticleParameter})";

        private static string Clock(int seconds) =>
            $"{seconds / 3600}:{seconds / 60 % 60:00}";

        private static string Excerpt(string value, int length)
        {
            value = value.Trim();
            return value.Length <= length ? value : value[..length] + "...";
        }

        public static string StripHtml(string html)
        {
            if (string.IsNullOrEmpty(html))
                return html;
            var text = Regex.Replace(html, @"<(br|/p|/li|/h\d|/div)\b[^>]*>", " ", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, "<[^>]*>", "");
            return Regex.Replace(WebUtility.HtmlDecode(text), @"\s+", " ").Trim();
        }

        private static readonly HashSet<string> _allowedTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "p", "br", "ul", "ol", "li", "strong", "b", "em", "i", "u", "h3", "h4", "blockquote",
            // inject documents are asked for tables of indicators and timelines
            "table", "thead", "tbody", "tr", "th", "td"
        };

        // a table keeps the border and spacing the prompts ask for, as small numbers; every other attribute is dropped
        private static readonly string[] _tableAttributes = ["border", "cellpadding", "cellspacing"];

        // a parser-based allowlist, so no arrangement of brackets or an unterminated tag gets markup past it: tags outside
        // the list are unwrapped to their text, and those whose content is code or hidden markup go with it
        private static HtmlSanitizer NewSanitizer()
        {
            var sanitizer = new HtmlSanitizer(new Ganss.Xss.HtmlSanitizerOptions
            {
                AllowedTags = _allowedTags,
                AllowedAttributes = new HashSet<string>(_tableAttributes, StringComparer.OrdinalIgnoreCase),
                AllowedCssProperties = new HashSet<string>(),
                AllowedSchemes = new HashSet<string>(),
                UriAttributes = new HashSet<string>(),
                AllowedAtRules = new HashSet<CssRuleType>(),
            })
            { KeepChildNodes = true };
            sanitizer.RemovingTag += (_, e) =>
            {
                if (_droppedWithContent.Contains(e.Tag.LocalName))
                    e.Tag.TextContent = "";
            };
            sanitizer.PostProcessNode += (_, e) =>
            {
                if (e.Node is not AngleSharp.Dom.IElement element)
                    return;
                foreach (var name in _tableAttributes)
                {
                    var value = element.GetAttribute(name);
                    if (value != null && (element.LocalName != "table" || !Regex.IsMatch(value.Trim(), @"^\d{1,2}$")))
                        element.RemoveAttribute(name);
                    else if (value != null)
                        element.SetAttribute(name, value.Trim());
                }
            };
            return sanitizer;
        }

        private static readonly HashSet<string> _droppedWithContent = new(StringComparer.OrdinalIgnoreCase)
        {
            "script", "style", "noscript", "template", "textarea", "title", "iframe", "object", "embed", "svg", "math", "xmp", "noembed", "noframes"
        };

        private static readonly HtmlSanitizer _sanitizer = NewSanitizer();

        /// <summary>
        /// Keeps the formatting the editor offers and nothing else: unknown tags go, and every attribute goes but a table's
        /// border and spacing, so the model cannot add scripts, styles or links.
        /// </summary>
        public static string CleanHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return html;
            html = _sanitizer.Sanitize(html);
            html = html.Trim();
            // plain text from the model still renders as a paragraph
            return html.StartsWith('<') ? html : $"<p>{html}</p>";
        }
    }
}
