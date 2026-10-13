namespace Bdgd.OpenDss;

// Conversion options; the defaults reproduce bdgd2opendss (and the ANEEL ProgGeoPerdas) with no adjustments.
// The names in parentheses are the bdgd2opendss settings.
public sealed class OpenDssExportOptions
{
    // Redirects the existing distributed generation (UGBT/UGMT, as Generators with a solar curve) in the masters
    // (intAddGDs). The GD files are always written.
    public bool IncludeDistributedGeneration { get; set; }

    // vminpu of the loads (dblVPUMin): below it OpenDSS turns the load into a constant impedance.
    public double LoadVMinPu { get; set; } = 0.5;

    // Load models of the two halves of each consumer (intAdequarModeloCarga): 1 -> 2 and 3 (ANEEL), 2 -> 1 and 1, 3 -> 3 and 3.
    public int LoadModel { get; set; } = 1;

    // vminpu 0.93 for MT loads and 0.92 for BT loads instead of LoadVMinPu (intAdequarTensaoCargasMT/BT).
    public bool AdjustMtLoadVMin { get; set; }
    public bool AdjustBtLoadVMin { get; set; }

    // Caps the source voltage (CTMT.TEN_OPE) at 1.05 pu (intAdequarTensaoSuperior).
    public bool LimitUpperVoltage { get; set; }

    // Service drops (RAMLIG) limited to 30 m (intAdequarRamal).
    public bool LimitServiceDrop { get; set; }

    // Uses UNTRMT.TAP on the transformer secondary (intAdequarTapTrafo).
    public bool UseTransformerTaps { get; set; }

    // BT loads limited to 92% of the kVA of their transformer (intAdequarPotenciaCarga).
    public bool LimitBtLoadPower { get; set; }

    // Comments out the transformers without load (intAdequarTrafoVazio).
    public bool CommentEmptyTransformers { get; set; }

    // Third-party lines become 1 mΩ jumpers (intNeutralizarRedeTerceiros).
    public bool NeutralizeThirdPartyNetworks { get; set; }

    // Makes the BT conductors consistent with the network (BtPhaseRepair). Off: same model as bdgd2opendss,
    // where an inconsistent registry leaves floating conductors and the power flow may not converge.
    public bool RepairBtPhases { get; set; } = true;

    // Caps the target of the regulators (EQRE.TEN_REG, pu) registered above RegulatorCapAbovePu at this value;
    // null = as registered. Copel registers 1.1, which keeps the MT above 1.05 pu with no GD.
    public double? MaxRegulatorTargetPu { get; set; }

    // Which regulators MaxRegulatorTargetPu applies to: those registered above this target (pu). null = above
    // the cap itself. E.g. cap 1.03 above 1.05: a TEN_REG of 1.1 becomes 1.03, a TEN_REG of 1.04 is kept.
    public double? RegulatorCapAbovePu { get; set; }

    // Writes buscoords.csv (gerCoord).
    public bool WriteBusCoords { get; set; } = true;
}
