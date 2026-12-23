As of version 1.6.0, Blueprint transitioned to a new permissions model, allowing for more granular access control to different features of the application. This document will detail how the new system works.

# Permissions

Access to features of Blueprint are governed by sets of Permissions. Permissions can apply globally or on a per MSEL basis. Examples of global Permissions are:

- CreateMsels - Allows creation of new MSELs.
- ViewUnits - Allows viewing all Units and their Users and Groups
- ManageUsers - Allows for making changes to Users.

The Administration area now can be accessed by any User with View or Manage Permission to an Administration function (e.g. ViewOrganizations, ManageGroups, etc), but only the areas they have Permissions for will be accessible in the sidebar menu.

There are many more Permissions available. They can be viewed by going to the new Roles section of the Administration area.

# Roles

Permissions can be applied to Users by grouping them into Roles. System Roles are the only Roles used in Blueprint:

- System Roles - Each User can have a System Role applied to them that gives global Permissions across all of Blueprint. The three default System Roles are:

  - Administrator - Has all Permissions within the system.
  - Content Developer - Has the `CreateMsels` Permission. The User who creates a MSEL counts as its Owner, so Users in this Role can create MSELs and view, edit, manage, and push their own, but not other Users' MSELs unless they are given a MSEL Role on them. Being on one of a MSEL's Teams only lets them see what its participants see. Like anyone who can create MSELs, they can view MSEL templates and the template libraries. They can't change global settings, Catalogs, or a Catalog's Injects.
  - Observer - Has every View Permission, such as `ViewMsels`, except the one that shows AI costs. Users in this role can view all MSELs, but cannot make any changes.

  These are the seeded defaults. Users with the `ManageRoles` Permission can change the Permissions of the Content Developer and Observer Roles, but can only give a Role Permissions they hold themselves.

  Custom System Roles can be created by Users with the `ManageRoles` Permission that include whatever Permissions they hold themselves. This can be done in the Roles section of the Administration area.

A User can be assigned a Role in the Users section of the Administration area.

- MSEL Roles - On a MSEL's Contributors tab, a member of one of the MSEL's Units can be given one or more roles on that MSEL:

  - Owner - Everything below, plus pushing and pulling integrations and managing the MSEL itself.
  - Editor - Edits the MSEL's scenario events, including their automation tasks, and tests those tasks against a Player view the User can see. Watches the Facilitator View read-only.
  - Approver - Edits like an Editor and approves Status values. Watches the Facilitator View read-only.
  - Move Editor - Edits the MSEL's moves.
  - Evaluator - Rates teams on the Assessor View.
  - Facilitator - Runs the deployed MSEL from the Facilitator View: starts its moves and groups, pauses its scheduled automation, and runs, reruns and cancels its automation tasks.
  - Viewer - Reads the MSEL.

  The MSEL's creator holds every MSEL Role. A User on one of the MSEL's Teams without a MSEL Role is a participant and sees only its Exercise View, and its Tasks page: the automation tasks marked "Participants can run it", with how each went and the exercise's score, but not their actions, parameters or output. A participant runs those tasks while the MSEL is deployed and its automation is not paused. So can any contributor, and a User with `EditMsels`; `ViewMsels` reads the Tasks page but runs nothing.

Roles can also optionally be integrated with your Identity Provider. See Identity Provider Integration below.

# Seed Data

The SeedData section of appsettings.json has been changed to support the new model. You can now use this section to add Roles and Users on application startup. See appsettings.json for examples.

SeedData will only add objects if they do not exist. It will not modify existing Roles and Users so as not to undo changes made in the application on every restart. It will re-create objects if they are deleted in the application, so be sure to remove them from SeedData if they are no longer wanted.

# Identity Provider Integration

Roles can optionally be integrated with the Identity Provider that is being used to authenticate to Blueprint. There are new settings under `ClaimsTransformation` to configure this integration. See appsettings.json. This integration is compatible with any Identity Provider that is capable of putting Roles into the auth token.

## Roles

If enabled, Roles from the User's auth token will be applied as if the Role was set on the User directly in Blueprint. The Role must exist in Blueprint and the name of the Role in the token must match exactly with the name of the Role in the token.

- UseRolesFromIdp: If true, Roles from the User's auth token will be used. Defaults to true.
- RolesClaimPath: The path within the User's auth token to look for Roles. Defaults to Keycloak's default value of `realm_access.roles`.

  Example: If the defaults are set, Blueprint will apply the `Content Developer` Role to a User whose token contains the following:

```json
  realm_access {
    roles: [
        "Content Developer"
    ]
  }
```

If multiple Roles are present in the token, or if one Role is in the token and one Role is set directly on the User in Blueprint, the Permissions of all of the Roles will be combined.

## Keycloak

If you are using Keycloak as your Identity Provider, Roles should work by default if you have not changed the default `RolesClaimPath`. You may need to adjust this value if your Keycloak is configured to put Roles in a different location within the token.

# Migration

## Upgrading from 1.10.0 or earlier

The upgrade limits the `Content Developer` Role to the User's own MSELs:

- The Role loses `ViewMsels`, `EditMsels` and `ManageMsels`. If its Permissions were changed on the Roles page, the Role is left as it is. Adding `UseAI` doesn't count as a change: the Role is limited and keeps `UseAI`.
- Reverting the upgrade doesn't give the Role its old Permissions back.

To keep the old access, add the Permissions back to the Role on the Roles page of the Administration area, or give the Users a custom Role.

## Upgrading from a version prior to 1.6.0

When moving from a version prior to 1.6.0, the database will be migrated from the old Permissions system to the new one. The end result should be no change in access to any existing Users, except that the changes in the section above also apply.

- Any existing Users with the old `SystemAdmin` Permission will be migrated to the new `Administrator` Role
- Any existing Users with the old `ContentDeveloper` Permissions will be migrated to the new `Content Developer` Role

Be sure to double check all of your Roles and Team Memberships once the migration is complete.
