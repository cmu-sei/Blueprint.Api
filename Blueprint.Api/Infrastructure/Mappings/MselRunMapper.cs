// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Blueprint.Api.Data.Models;
using Blueprint.Api.ViewModels;
using Riok.Mapperly.Abstractions;

namespace Blueprint.Api.Infrastructure.Mappings;

/// <summary>MSEL runs' mappings.</summary>
[Mapper]
public static partial class MselRunMapper
{
    // the stored snapshot, statement record and CITE submissions are large and read through their own routes
    [MapperIgnoreSource(nameof(MselRunEntity.MselSnapshotJson))]
    [MapperIgnoreSource(nameof(MselRunEntity.RecordJson))]
    [MapperIgnoreSource(nameof(MselRunEntity.CiteSubmissionsJson))]
    public static partial MselRun ToMselRun(this MselRunEntity source);
}
