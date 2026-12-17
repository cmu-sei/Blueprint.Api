// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Blueprint.Api.Data.Enumerations;

namespace Blueprint.Api.ViewModels
{
    public class Msel : Base
    {
        public Guid Id { get; set; }

        // A MSEL must be named. Required rejects null, "" and whitespace-only values (it trims
        // before testing), which ValidateModelStateFilter turns into a 400 for both createMsel
        // and updateMsel — the only two endpoints that bind a Msel from the request body.
        [Required]
        public string Name { get; set; }
        public string Description { get; set; }
        public MselItemStatus Status { get; set; }
        public string IntegrationStatus { get; set; }
        public bool UsePlayer { get; set; }
        public Guid? PlayerViewId { get; set; }
        public IntegrationType PlayerIntegrationType { get; set; }
        /// <summary>The Player view template a push clones; while one is linked, the MSEL's own applications and files are not pushed.</summary>
        public Guid? PlayerViewTemplateId { get; set; }
        /// <summary>The linked template's name, as Player gave it when the template was linked.</summary>
        public string PlayerViewTemplateName { get; set; }
        /// <summary>The view template the MSEL's Player applications, team roles and files were last stored from, when and by whom.</summary>
        public string PlayerViewStoredFromName { get; set; }
        public DateTime? PlayerViewStoredDate { get; set; }
        public Guid? PlayerViewStoredBy { get; set; }
        public bool UseGallery { get; set; }
        public Guid? GalleryCollectionId { get; set; }
        public Guid? GalleryExhibitId { get; set; }
        public IntegrationType GalleryIntegrationType { get; set; }
        public bool UseCite { get; set; }
        public Guid? CiteEvaluationId { get; set; }
        public Guid? CiteScoringModelId { get; set; }
        public string ArticleMarking { get; set; }
        public string ArticleMarkingText { get; set; }
        public IntegrationType CiteIntegrationType { get; set; }
        public bool UseCaster { get; set; }
        public Guid? CasterDirectoryId { get; set; }
        public Guid? CasterWorkspaceId { get; set; }
        public Guid? CasterRunId { get; set; }
        public IntegrationType CasterIntegrationType { get; set; }
        public bool IsTemplate { get; set; }
        public DateTime StartTime { get; set; }

        // The exercise window is stored as StartTime plus a duration, so an end time that precedes
        // the start is exactly a negative DurationSeconds. Zero stays legal — it means no window
        // has been set yet.
        [Range(0, int.MaxValue, ErrorMessage = "The exercise duration cannot be negative; the end time must not precede the start time.")]
        public int DurationSeconds { get; set; }
        public bool ShowTimeOnScenarioEventList { get; set; }
        public bool ShowTimeOnExerciseView { get; set; }
        public int TimeDisplayOrder { get; set; }
        public bool ShowMoveOnScenarioEventList { get; set; }
        public bool ShowMoveOnExerciseView { get; set; }
        public int MoveDisplayOrder { get; set; }
        public bool ShowGroupOnScenarioEventList { get; set; }
        public bool ShowGroupOnExerciseView { get; set; }
        public int GroupDisplayOrder { get; set; }
        public bool ShowIntegrationTargetOnScenarioEventList { get; set; }
        public bool ShowIntegrationTargetOnExerciseView { get; set; }
        public int IntegrationTargetDisplayOrder { get; set; }
        public bool ShowTimeOnAssessorView { get; set; }
        public bool ShowMoveOnAssessorView { get; set; }
        public bool ShowGroupOnAssessorView { get; set; }
        public bool ShowIntegrationTargetOnAssessorView { get; set; }
        public bool HideNamesOnAssessorView { get; set; }
        public bool ShowTimeOnFacilitatorView { get; set; }
        public bool ShowMoveOnFacilitatorView { get; set; }
        public bool ShowGroupOnFacilitatorView { get; set; }
        public bool ShowIntegrationTargetOnFacilitatorView { get; set; }
        // the running exercise's state; written by the push and the Facilitator View, never by an edit
        public int? CurrentMoveNumber { get; set; }
        public int? CurrentGroupNumber { get; set; }
        public DateTime? CurrentGroupStartedAt { get; set; }
        public bool AutomationPaused { get; set; }
        public Guid? AutomationTestPlayerViewId { get; set; }
        public virtual ICollection<Move> Moves { get; set; } = new HashSet<Move>();
        public virtual ICollection<DataField> DataFields { get; set; } = new HashSet<DataField>();
        public virtual ICollection<ScenarioEvent> ScenarioEvents { get; set; } = new HashSet<ScenarioEvent>();
        public ICollection<Team> Teams { get; set; } = new List<Team>();
        public ICollection<Unit> Units { get; set; } = new List<Unit>();
        public ICollection<UserMselRole> UserMselRoles { get; set; } = new List<UserMselRole>();
        public string HeaderRowMetadata { get; set; }
        // IEEE 2881 (LMT) metadata fields
        public string EducationalLevel { get; set; }
        public string Subject { get; set; }
        public string Keywords { get; set; }
        public string EducationalUse { get; set; }
        public string CourseMode { get; set; }
        public string Language { get; set; }
        public DateTime? ImageDateModified { get; set; }
        /// <summary>The stage of building the MSEL from its AI draft still to run: Injects, Articles or Finish; empty once it is built</summary>
        public string AiDraftStage { get; set; }
        public virtual ICollection<Organization> Organizations { get; set; } = new HashSet<Organization>();
        public ICollection<Card> Cards { get; set; } = new List<Card>();
        public List<string> GalleryArticleParameters { get; set; } = new List<string>(); // the parameters that must be sent to Gallery to define an Article
        public List<string> GallerySourceTypes { get; set; } = new List<string>(); // the source types that must be sent to Gallery to define an Article
        public List<string> GalleryItemStatuses { get; set; } = new List<string>(); // the statuses (colors) a Gallery Article can have
        public virtual ICollection<CiteDuty> CiteDuties { get; set; } = new HashSet<CiteDuty>();
        public virtual ICollection<CiteAction> CiteActions { get; set; } = new HashSet<CiteAction>();
        public virtual ICollection<PlayerApplication> PlayerApplications { get; set; } = new HashSet<PlayerApplication>();
        public ICollection<MselPage> Pages { get; set; } = new List<MselPage>();
        public virtual ICollection<Invitation> Invitations { get; set; } = new HashSet<Invitation>();
        public ICollection<MselCompetency> MselCompetencies { get; set; } = new List<MselCompetency>();
        public ICollection<MselTechnique> MselTechniques { get; set; } = new List<MselTechnique>();
   }

    /// <summary>A picture made for a MSEL and not yet saved, for the planner to keep or not</summary>
    public class MselImagePreview
    {
        /// <summary>The picture as a data URI</summary>
        public string Image { get; set; }
    }

    /// <summary>What the MSEL's generated picture should show or change, in the planner's words</summary>
    public class MselImageRequest
    {
        public string Prompt { get; set; }
    }
}
