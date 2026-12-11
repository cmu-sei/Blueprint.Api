// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

namespace Blueprint.Api.Data.Enumerations
{
    public enum MselItemStatus
    {
        Pending = 0,
        Entered = 10,
        Approved = 20,
        Complete = 30,
        Pushing = 35,
        Pulling = 36,
        Deployed = 40,
        Archived = 50
    }

    // a run of a MSEL: requested and pushing, live, ended by the planner, then its integrations removed.
    // A push that stops on an error is Failed until a Caster retry makes it Deploying again or a cancel
    // removes what it made and leaves it Cancelled. Removed and Cancelled runs are closed; the others are open.
    public enum MselRunStatus
    {
        Deploying = 10,
        Active = 20,
        Ended = 30,
        Removed = 40,
        Failed = 50,
        Cancelled = 60
    }

    public enum IntegrationType
    {
        Deploy = 10,
        // Clone = 20,  add this when cloning is implemented
        Connect = 30
    }

    // when Blueprint starts the Steamfitter scenario it pushes; Steamfitter runs no task until it is started
    public enum SteamfitterScenarioStartMode
    {
        Manual = 0,
        OnPush = 10,
        AtStartTime = 20
    }

    public enum EventType
    {
        Inject = 10,
        Information = 20,
        Facilitation = 30
    }

    public enum EventExecutionStatus
    {
        Executed = 10,
        Completed = 20,
        Succeeded = 30,
        Failed = 40,
        Expired = 50
    }

    public enum DataFieldType
    {
        String = 0,
        Integer = 10,
        Double = 20,
        Boolean = 30,
        DateTime = 40,
        Organization = 50,    // includes teams and organizations, currently used for the from
        Html = 60,
        Card = 70,
        SourceType = 80,
        Team = 90,    // a single team, currently used for the team assigned to an inject
        TeamsMultiple = 100,    // currently used for the to of an inject
        Status = 110,    // used for the status of the inject as it is being created and approved
        User = 120,    // user assigned to the inject.  For execution, etc.
        Checkbox = 130,    // used to track statuses about the inject.
        Url = 140,    // link to other information
        Move = 150,     // values will be filled from the MSEL moves
        // 160 is not reused: it was DeliveryMethod, then IntegrationTarget, and older databases may still hold it
        Competency = 170,    // competencies (e.g., NICE Framework tasks) for tracking and xAPI logging
        IpAddress = 180,    // a single IPv4 or IPv6 address
        Network = 190,    // an IPv4 or IPv6 network in CIDR form (10.1.0.0/24)
        AttackTechnique = 200,    // A technique from the MSEL's attack technique pool
        DefensiveTechnique = 201    // A technique from the MSEL's defensive technique pool
    }

    public enum MselRole
    {
        Owner = 10,
        Editor = 20,
        Approver = 30,
        MoveEditor = 40,
        Viewer = 50,
        Evaluator = 60
    }

    public enum GalleryArticleParameter
    {
        Name,
        Description,
        Status,
        SourceType,
        SourceName,
        Url,
        DatePosted,
        OpenInNewTab,
        CardId,
        ToOrg,
        FromOrg,
        Summary
    }

    // Gallery article statuses, named for the color the wall shows, best to worst
    public enum GalleryItemStatus
    {
        Gray,
        Green,
        Yellow,
        Orange,
        Red
    }

    public enum GallerySourceType
    {
        News,
        Social,
        Email,
        Phone,
        Intel,
        Reporting,
        Orders
    }

    public enum SteamfitterTaskAction
    {
        // http actions
        http_get = 11,
        http_post = 12,
        http_put = 13,
        http_delete = 14
    }

    public enum SteamfitterTaskTrigger
    {
        Time = 1,
        Success = 2,
        Failure = 3,
        Completion = 4,
        Expiration = 5,
        Manual = 6
    }

    public enum IntegrationTarget
    {
        Gallery,
        Steamfitter
    }

    public enum SteamfitterIntegrationType
    {
        // blueprint helpers
        Notification = 1,
        Email = 2,
        SituationUpdate = 3,
        // steamfitter http actions
        http_get = 11,
        http_post = 12,
        http_put = 13,
        http_delete = 14,

    }

    public enum SystemPermission
    {
        CreateMsels = 1,
        ViewMsels = 2,
        EditMsels = 3,
        ManageMsels = 4,
        ViewUnits = 5,
        ManageUnits = 6,
        ViewOrganizations = 7,
        ManageOrganizations = 8,
        ViewDataFields = 9,
        ManageDataFields = 10,
        ViewInjectTypes = 11,
        ManageInjectTypes = 12,
        ViewCatalogs = 13,
        ManageCatalogs = 14,
        ViewGalleryCards = 15,
        ManageGalleryCards = 16,
        ViewCiteActions = 17,
        ManageCiteActions = 18,
        ViewCiteDuties = 19,
        ManageCiteDuties = 20,
        ViewUsers = 21,
        ManageUsers = 22,
        ViewRoles = 23,
        ManageRoles = 24,
        ViewGroups = 25,
        ManageGroups = 26,
        ViewCompetencyFrameworks = 27,
        ManageCompetencyFrameworks = 28,
        ViewPlayerApplications = 29,
        ManagePlayerApplications = 30,
        /// <summary>Use AI: draft and build MSELs, ask AI, write with AI, and make images and audio</summary>
        UseAi = 31,
        /// <summary>See what AI calls cost: the estimated dollar amounts in the AI usage table</summary>
        ViewAiCosts = 32
    }

    // CITE's own values, as its database stores them. The CITE client numbers its copies of these
    // 0, 1, 2..., so convert between the two by name.
    public enum CiteScoringOptionSelection
    {
        Single = 0,
        Multiple = 10,
        None = 20
    }

    public enum CiteRightSideDisplay
    {
        ScoreSummary = 0,
        HtmlBlock = 10,
        EmbeddedUrl = 20,
        Scoresheet = 30,
        None = 40
    }

    /// <summary>The file format a technique framework's releases are published in.</summary>
    public enum TechniqueFileFormat
    {
        StixBundle = 0,
        JsonLdOntology = 1
    }

}
