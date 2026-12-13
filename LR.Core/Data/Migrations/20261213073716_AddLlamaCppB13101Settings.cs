using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations;

/// <inheritdoc />
public partial class _20261213073716_AddLlamaCppB13101Settings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<float>(
            name: "AdaptiveDecay",
            table: "ModelPresets",
            type: "REAL",
            nullable: true);

        migrationBuilder.AddColumn<float>(
            name: "AdaptiveTarget",
            table: "ModelPresets",
            type: "REAL",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "BackendSampling",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "CheckpointMinStep",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ExtraArgs",
            table: "ModelPresets",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "LazyMode",
            table: "ModelPresets",
            type: "TEXT",
            maxLength: 16,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "MediaAllowPrivateUrls",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<float>(
            name: "MoeCacheCpuShare",
            table: "ModelPresets",
            type: "REAL",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "MoeCacheMib",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "NCpuFfn",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "NoHost",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "OpOffload",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "SpecDraftBackendSampling",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "SpecDraftCpuMoe",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "SpecDraftNCpuMoe",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "SpecDraftNUbatch",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SpecDraftOverrideTensor",
            table: "ModelPresets",
            type: "TEXT",
            maxLength: 1024,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SpecDraftSampling",
            table: "ModelPresets",
            type: "TEXT",
            maxLength: 16,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "SpecDraftThreadsBatch",
            table: "ModelPresets",
            type: "INTEGER",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AdaptiveDecay",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "AdaptiveTarget",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "BackendSampling",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "CheckpointMinStep",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "ExtraArgs",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "LazyMode",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "MediaAllowPrivateUrls",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "MoeCacheCpuShare",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "MoeCacheMib",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "NCpuFfn",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "NoHost",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "OpOffload",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "SpecDraftBackendSampling",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "SpecDraftCpuMoe",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "SpecDraftNCpuMoe",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "SpecDraftNUbatch",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "SpecDraftOverrideTensor",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "SpecDraftSampling",
            table: "ModelPresets");

        migrationBuilder.DropColumn(
            name: "SpecDraftThreadsBatch",
            table: "ModelPresets");
    }
}
