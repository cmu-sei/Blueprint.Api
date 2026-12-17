// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Blueprint.Api.Data.Enumerations;

namespace Blueprint.Api.Data.Models
{
    public class MselEntity : BaseEntity
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public MselItemStatus Status { get; set; }
        public string IntegrationStatus { get; set; }
        public bool UsePlayer { get; set; }
        public Guid? PlayerViewId { get; set; }
        public IntegrationType PlayerIntegrationType { get; set; }
        // the Player view template a push clones instead of building a view from the MSEL's own
        // applications and files; its name is kept so the MSEL can show it without asking Player
        public Guid? PlayerViewTemplateId { get; set; }
        public string PlayerViewTemplateName { get; set; }
        // the view template the MSEL's Player applications, team roles and files were last stored from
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
        /// <summary>The banner on the MSEL's Gallery articles and pages: None, Exercise, Tlp or Classification</summary>
        public string ArticleMarking { get; set; }
        /// <summary>The TLP level, or the classification banner's text</summary>
        public string ArticleMarkingText { get; set; }
        public string CiteScoringModelName { get; set; }
        public IntegrationType CiteIntegrationType { get; set; }
        public bool UseCaster { get; set; }
        public Guid? CasterDirectoryId { get; set; }
        public Guid? CasterWorkspaceId { get; set; }
        public Guid? CasterRunId { get; set; }
        public IntegrationType CasterIntegrationType { get; set; }
        public bool IsTemplate { get; set; }
        public DateTime StartTime { get; set; }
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
        public bool ShowTimeOnFacilitatorView { get; set; } = true;
        public bool ShowMoveOnFacilitatorView { get; set; } = true;
        public bool ShowGroupOnFacilitatorView { get; set; } = true;
        public bool ShowIntegrationTargetOnFacilitatorView { get; set; }
        // where the deployed exercise is, as the Facilitator View last started it
        public int? CurrentMoveNumber { get; set; }
        public int? CurrentGroupNumber { get; set; }
        public DateTime? CurrentGroupStartedAt { get; set; }
        // stops the scheduler from starting tasks at their event time; manual runs still work
        public bool AutomationPaused { get; set; }
        // the Player view an author last tested the MSEL's automation tasks against
        public Guid? AutomationTestPlayerViewId { get; set; }
        public virtual ICollection<MoveEntity> Moves { get; set; } = new HashSet<MoveEntity>();
        public virtual ICollection<DataFieldEntity> DataFields { get; set; } = new HashSet<DataFieldEntity>();
        public virtual ICollection<ScenarioEventEntity> ScenarioEvents { get; set; } = new HashSet<ScenarioEventEntity>();
        public virtual ICollection<TeamEntity> Teams { get; set; } = new HashSet<TeamEntity>();
        public virtual ICollection<MselUnitEntity> MselUnits { get; set; } = new HashSet<MselUnitEntity>();
        public virtual ICollection<OrganizationEntity> Organizations { get; set; } = new HashSet<OrganizationEntity>();
        // the range: its networks and the hosts on them
        public virtual ICollection<NetworkEntity> Networks { get; set; } = new HashSet<NetworkEntity>();
        public virtual ICollection<HostEntity> Hosts { get; set; } = new HashSet<HostEntity>();
        public virtual ICollection<UserMselRoleEntity> UserMselRoles { get; set; } = new HashSet<UserMselRoleEntity>();
        public string HeaderRowMetadata { get; set; }
        // IEEE 2881 (LMT) metadata fields
        public string EducationalLevel { get; set; }
        public string Subject { get; set; }
        public string Keywords { get; set; }
        public string EducationalUse { get; set; }
        public string CourseMode { get; set; }
        public string Language { get; set; }
        public DateTime? ImageDateModified { get; set; }
        // a MSEL built from an AI draft as it is written: the draft and the planner's answers, as JSON, and the stage
        // still to run (Injects, Articles, Finish), which is empty once the MSEL is built
        public string AiDraft { get; set; }
        public string AiDraftStage { get; set; }
        // the CITE scoring model the MSEL authors itself, pushed to CITE instead of CiteScoringModelId
        public virtual MselScoringModelEntity ScoringModel { get; set; }
        // the copy of the Caster directory the MSEL deploys, which a push imports where the directory is not
        public virtual MselCasterExportEntity CasterExport { get; set; }
        public virtual ICollection<CardEntity> Cards { get; set; } = new HashSet<CardEntity>();
        public virtual ICollection<CiteDutyEntity> CiteDuties { get; set; } = new HashSet<CiteDutyEntity>();
        public virtual ICollection<CiteActionEntity> CiteActions { get; set; } = new HashSet<CiteActionEntity>();
        public virtual ICollection<PlayerApplicationEntity> PlayerApplications { get; set; } = new HashSet<PlayerApplicationEntity>();
        public virtual ICollection<PlayerFileEntity> PlayerFiles { get; set; } = new HashSet<PlayerFileEntity>();
        public virtual ICollection<MselPageEntity> Pages { get; set; } = new HashSet<MselPageEntity>();
        public virtual ICollection<InvitationEntity> Invitations { get; set; } = new HashSet<InvitationEntity>();
        public virtual ICollection<MselCompetencyEntity> MselCompetencies { get; set; } = new HashSet<MselCompetencyEntity>();
        public virtual ICollection<MselTechniqueEntity> MselTechniques { get; set; } = new HashSet<MselTechniqueEntity>();
    }
}
