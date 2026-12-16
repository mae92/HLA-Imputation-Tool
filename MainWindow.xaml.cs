using ClosedXML.Excel;
using HLAImputation.Models;
using HLAImputation.Services;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace HLAImputation
{
    public partial class MainWindow : Window
    {
        private List<InputRecord>? _rawInputData;
        private List<InputRecord>? _effectiveInputData;
        private List<InputRecord>? _inputData;

        private readonly ReferenceStore _refStore;
        private readonly ImputationEngine _engine;
        private readonly DataCleaning _dataCleaning;
        private readonly GGroupConversionService _gGroupService;

        private SerologyToOneFieldMolService? _seroService;
        private List<InputRecord>? _imputationWorklist;

        private readonly Dictionary<string, string> _variantToBaseTx = new(StringComparer.OrdinalIgnoreCase);

        private QCService _qcService = new QCService();
        private string _standardizedQcReport = "";

        private AlleleToSerologyService? _alleleToSerologyService;

        private List<InputRecord> _lastTransformedInputs = new();
        // Full-resolution harmonized input for serological QC only.
        private List<InputRecord> _serologyQcBaseline = new();

        private CancellationTokenSource? _cts;

        // Prevent queued progress updates from modifying final results.
        private bool _finalResultsReady = false;

        private ObservableCollection<ImputedDisplay> _allResults = new();

        // Reviewer-requested detailed result collections.
        //
        // These are populated only after serological variants have
        // been collapsed to the winning variant for each base TxID.
        private readonly List<TopDiplotypeExportRow>
            _topDiplotypeRows = new();

        // Top 15 independently ranked unphased genotype groups.
        private readonly List<TopUnphasedGenotypeExportRow>
            _topUnphasedGenotypeRows = new();

        // Rank-1 unphased imputed result for each sample.
        private readonly List<ImputedDisplay>
            _unphasedImputedResults = new();

        // Reverse molecular-to-antigen converter used for the
        // reviewer-requested antigen-association accuracy metrics.
        private AntigenAssociationService?
            _antigenService;

        // mismatch maps keyed by "TxID|PropertyName"
        private readonly Dictionary<string, bool> _inputMismatchMap = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> _resultMismatchMap = new(StringComparer.OrdinalIgnoreCase);

        // converters (must exist in your project)
        private readonly InputMismatchToBrushConverter _inputBrushConverter = new();
        private readonly ResultMismatchToBrushConverter _resultBrushConverter = new();

        // ✅ Run settings snapshot (used for Export "Run Settings" tab)
        private Dictionary<string, string> _lastRunSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ✅ Lock because iterative approach temporarily overrides _engine.UseLocus per sample attempt
        private readonly object _engineLock = new object();

        // for reference db rebuild progress
        private bool _referenceInitializationStarted;
        private bool _referenceInitializationComplete;


        public MainWindow()
        {
            InitializeComponent();

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;

            string refCsvPath = System.IO.Path.Combine(baseDir, "Reference", "A-C-B-DRB-DQ-DP_Haplotypes_Dataframe.csv");

            if (!System.IO.File.Exists(refCsvPath))
            {
                MessageBox.Show(
                    "Reference CSV not found:\n" +
                    refCsvPath);

                Close();
                return;
            }

            string gGroupTablePath = System.IO.Path.Combine(baseDir, "Reference", "g-group_conversion_table.csv");

            if (!System.IO.File.Exists(gGroupTablePath))
            {
                MessageBox.Show(
                    "G-Group table not found:\n" +
                    gGroupTablePath);

                Close();
                return;
            }


            string serologyMapPath =
                System.IO.Path.Combine(
                    baseDir,
                    "Reference",
                    "Antigen_to_OneFieldMol_Final_02192024.csv");

            _seroService = System.IO.File.Exists(serologyMapPath)
                ? new SerologyToOneFieldMolService(serologyMapPath)
                : null;

            _antigenService =
                System.IO.File.Exists(serologyMapPath)
                    ? new AntigenAssociationService(
                    serologyMapPath)
        : null;

            string dbPath = System.IO.Path.Combine(
                baseDir,
                "Reference",
                "hapref.sqlite");

            MessageBox.Show(
                "Current Reference Database loading from:\n\n" +
                dbPath,
                "HLA Imputation Tool",
                MessageBoxButton.OK,
                MessageBoxImage.Information
            );

            if (!System.IO.File.Exists(dbPath))
            {
                MessageBox.Show(
                    "SQLite database not found:\n" +
                    dbPath +
                    "\n\nThe application will rebuild it from the reference CSV.");
            }

            _refStore = new ReferenceStore(refCsvPath, dbPath);

            _engine = new ImputationEngine(_refStore);


            _gGroupService = new GGroupConversionService(gGroupTablePath);
            _dataCleaning = new DataCleaning(_gGroupService);

            _qcService.GGroupService = _gGroupService;

            string serologyCsvPath = System.IO.Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "Reference",
                "Allele-to-serology reference_2008_holdsworth_exp_assigned.csv");

            try
            {
                _alleleToSerologyService =
                    new AlleleToSerologyService(serologyCsvPath);

                _qcService.AlleleToSerologyService =
                    _alleleToSerologyService;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "The allele-to-serology reference could not be loaded.\n\n" +
                    ex.Message +
                    "\n\nMolecular QC will remain available.",
                    "Serology Reference",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            InitSearchOrderDropdowns();

            // resolution change
            rbRaw.Checked += SettingsChanged_RefreshInputGrid;
            rbTwoField.Checked += SettingsChanged_RefreshInputGrid;
            rbOneField.Checked += SettingsChanged_RefreshInputGrid;

            // g-group toggle
            cbConvertToGGroup.Checked += SettingsChanged_RefreshAll;
            cbConvertToGGroup.Unchecked += SettingsChanged_RefreshAll;

            // filter
            cbShowOnlySuccessful.Checked += SettingsChanged_RefreshAll;
            cbShowOnlySuccessful.Unchecked += SettingsChanged_RefreshAll;

            // view toggles
            cbShowRawInput.Checked += SettingsChanged_RefreshAll;
            cbShowRawInput.Unchecked += SettingsChanged_RefreshAll;
            cbShowVariants.Checked += SettingsChanged_RefreshAll;
            cbShowVariants.Unchecked += SettingsChanged_RefreshAll;

            // input type toggle
            rbSerological.Checked += (s, e) => RebuildEffectiveInput();
            rbMolecular.Checked += (s, e) => RebuildEffectiveInput();

            Loaded += MainWindow_Loaded;
        }


        private async void MainWindow_Loaded(
    object sender,
    RoutedEventArgs e)
        {
            if (_referenceInitializationStarted)
                return;

            _referenceInitializationStarted = true;

            LoadingWindow? loadingWindow = null;

            try
            {
                // Ask ReferenceStore whether the database actually
                // needs to be rebuilt.
                bool rebuildRequired =
                    _refStore.RebuildRequired();


                // =====================================================
                // CASE 1:
                // Existing database is valid and current.
                //
                // NO loading window is displayed.
                // =====================================================

                if (!rebuildRequired)
                {
                    ImputeStatusText.Text =
                        "Loading reference database...";

                    await Task.Run(() =>
                    {
                        _refStore.EnsureBuilt();
                    });

                    // Load the Class II / DRB345 reference information
                    // from the existing database.
                    _dataCleaning.NullDrb345Reference =
                        _refStore.BuildClassIINullReference();

                    _referenceInitializationComplete = true;

                    ImputeStatusText.Text =
                        "Reference database ready.";

                    return;
                }


                // =====================================================
                // CASE 2:
                // Database is missing, invalid, or out of date.
                //
                // Display the loading window during reconstruction.
                // =====================================================

                loadingWindow = new LoadingWindow
                {
                    Owner = this,

                    WindowStartupLocation =
                        WindowStartupLocation.CenterOwner
                };


                loadingWindow.UpdateStatus(
                    "Preparing the HLA reference database...");

                loadingWindow.UpdateReferenceProgress(0);

                loadingWindow.UpdateDbProgress(0);


                loadingWindow.Show();

                loadingWindow.Activate();


                // Give WPF time to actually paint the loading window
                // before database construction begins.

                await System.Windows.Threading.Dispatcher.Yield(
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);


                // Perform the expensive database work away from
                // the WPF UI thread.

                await Task.Run(() =>
                {
                    _refStore.EnsureBuilt(

                        refPercent =>
                        {
                            loadingWindow.UpdateStatus(
                                $"Reading the reference panel... " +
                                $"{refPercent}%");

                            loadingWindow.UpdateReferenceProgress(
                                refPercent);
                        },

                        dbPercent =>
                        {
                            loadingWindow.UpdateStatus(
                                dbPercent < 100
                                    ? $"Building the SQLite reference database... " +
                                      $"{dbPercent}%"
                                    : "Reference database build complete.");

                            loadingWindow.UpdateDbProgress(
                                dbPercent);
                        });
                });


                // =====================================================
                // DATABASE BUILD COMPLETED
                // =====================================================

                loadingWindow.UpdateStatus(
                    "Loading the Class II reference information...");

                loadingWindow.UpdateReferenceProgress(100);

                loadingWindow.UpdateDbProgress(100);


                // Now that the SQLite database exists, construct
                // the DRB345 / Class II null-reference information.

                _dataCleaning.NullDrb345Reference =
                    _refStore.BuildClassIINullReference();


                _referenceInitializationComplete = true;

                ImputeStatusText.Text =
                    "Reference database ready.";


                // Leave the completed progress window visible very
                // briefly so the user can see that it reached 100%.

                await Task.Delay(350);
            }
            catch (Exception ex)
            {
                _referenceInitializationComplete = false;

                MessageBox.Show(
                    "The HLA reference database could not be initialized."
                    + "\n\nDatabase build error:"
                    + "\n" + ex.Message
                    + "\n\nInner error:"
                    + "\n" +
                    (ex.InnerException?.Message ?? "(none)"),
                    "Reference Database Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                ImputeStatusText.Text =
                    "Reference database initialization failed.";
            }
            finally
            {
                // loadingWindow is null during a normal startup
                // with an existing/current reference database.

                if (loadingWindow != null)
                {
                    loadingWindow.AllowClose();

                    loadingWindow.Close();
                }
            }
        }



        // ===========================================================
        // INPUT PREPROCESSING (RAW -> NORMALIZED -> OPTIONAL SERO MAP -> OPTIONAL EXPANSION)
        // ===========================================================

        // single sample
        private void SingleSample_Click(object sender, RoutedEventArgs e)
        {
            var window = new SingleSampleInputWindow
            {
                Owner = this
            };

            bool? accepted = window.ShowDialog();

            if (accepted != true || window.ResultRecord == null)
                return;

            LoadSingleSample(window.ResultRecord);
        }

        private void LoadSingleSample(InputRecord record)
        {
            _rawInputData = new List<InputRecord>
    {
        record
    };

            _allResults.Clear();
            _lastTransformedInputs.Clear();
            _serologyQcBaseline.Clear();
            _lastRunSettings.Clear();

            RebuildEffectiveInput();

            ImputeStatusText.Text =
                $"Loaded single sample: {record.TxID}";

            ImputeProgressBar.Value = 0;
            ImputePercentText.Text = "0%";
        }

        // batch
        private void RebuildEffectiveInput()
        {
            if (_rawInputData == null) return;

            _variantToBaseTx.Clear();

            var normalizedBase = _rawInputData.Select(AlleleInputNormalizer.NormalizeRecord).ToList();

            if (rbSerological.IsChecked == true && _seroService != null)
            {
                // one record per base sample for display/QC baseline
                _effectiveInputData = normalizedBase.Select(r => _seroService.ConvertRecord(r)).ToList();
                _inputData = _effectiveInputData;

                // expanded worklist for imputation
                var work = new List<InputRecord>();
                foreach (var r in normalizedBase)
                {
                    var variants = _seroService.ExpandRecordVariants(r, 50);
                    foreach (var v in variants)
                        _variantToBaseTx[v.TxID] = r.TxID;

                    work.AddRange(variants);
                }
                _imputationWorklist = work;
            }
            else
            {
                _effectiveInputData = normalizedBase;
                _inputData = _effectiveInputData;
                _imputationWorklist = _effectiveInputData;

                foreach (var r in _effectiveInputData)
                    _variantToBaseTx[r.TxID] = r.TxID;
            }

            RefreshInputGridDisplay();
            RefreshResultGridDisplay();
            UpdateMismatchMaps();
            UpdateQcReportForCurrentView();
        }

        // ===========================================================
        // DISPLAY: INPUT GRID (RAW vs VARIANTS vs PROCESSED)
        // ===========================================================
        private void RefreshInputGridDisplay()
        {
            if (_rawInputData == null) return;

            List<InputRecord>? sourceData;
            if (cbShowRawInput?.IsChecked == true)
                sourceData = _rawInputData;
            else if (cbShowVariants?.IsChecked == true)
                sourceData = _imputationWorklist;
            else
                sourceData = _inputData;

            if (sourceData == null) return;

            bool convertToGGroup = (cbConvertToGGroup?.IsChecked == true);
            string resolutionMode = GetResolutionMode();


            string ConvertForDisplay(string allele)
            {
                if (string.IsNullOrWhiteSpace(allele))
                    return "";

                // ✅ Raw mode → show untouched
                if (cbShowRawInput?.IsChecked == true || rbRaw.IsChecked == true)
                    return allele ?? "";

                string value = _dataCleaning.TransformAllele(allele, resolutionMode, convertToGGroup);

                // ✅ CLEAN DISPLAY ONLY FOR 2-FIELD MODE
                if (rbTwoField.IsChecked == true)
                {
                    if (value.EndsWith("G", StringComparison.OrdinalIgnoreCase) ||
                        value.EndsWith("P", StringComparison.OrdinalIgnoreCase))
                    {
                        value = value.Substring(0, value.Length - 1);
                    }
                }

                return value;
            }


            bool onlySuccess = (cbShowOnlySuccessful?.IsChecked == true);
            HashSet<string>? successSet = null;

            // Only filter by success if we have collapsed results (base TxIDs)
            if (onlySuccess && _allResults.Count > 0 && _allResults.Any(r => r.Success))
            {
                successSet = _allResults.Where(r => r.Success)
                                        .Select(r => r.TxID)
                                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                successSet = null; // do not filter if nothing succeeded
            }

            // helper to map variant IDs (Tx123.1) -> base IDs (Tx123)
            string BaseTx(string tx)
                => _variantToBaseTx.TryGetValue(tx, out var b) ? b : tx;

            var display = sourceData
                .Where(r => successSet == null || successSet.Contains(BaseTx(r.TxID)))
                .Select(x => new InputDisplay
                {
                    TxID = x.TxID,
                    Ethnicity = x.Ethnicity,
                    Type = x.PatType,
                    A1 = ConvertForDisplay(x.Loci["A"][0]),
                    A2 = ConvertForDisplay(x.Loci["A"][1]),
                    B1 = ConvertForDisplay(x.Loci["B"][0]),
                    B2 = ConvertForDisplay(x.Loci["B"][1]),
                    C1 = ConvertForDisplay(x.Loci["C"][0]),
                    C2 = ConvertForDisplay(x.Loci["C"][1]),
                    DRB11 = ConvertForDisplay(x.Loci["DRB1"][0]),
                    DRB12 = ConvertForDisplay(x.Loci["DRB1"][1]),
                    DRB3451 = x.Loci.ContainsKey("DRB345") ? ConvertForDisplay(x.Loci["DRB345"][0]) : "",
                    DRB3452 = x.Loci.ContainsKey("DRB345") ? ConvertForDisplay(x.Loci["DRB345"][1]) : "",
                    DQB11 = x.Loci.ContainsKey("DQB1") ? ConvertForDisplay(x.Loci["DQB1"][0]) : "",
                    DQB12 = x.Loci.ContainsKey("DQB1") ? ConvertForDisplay(x.Loci["DQB1"][1]) : "",
                    DQA11 = x.Loci.ContainsKey("DQA1") ? ConvertForDisplay(x.Loci["DQA1"][0]) : "",
                    DQA12 = x.Loci.ContainsKey("DQA1") ? ConvertForDisplay(x.Loci["DQA1"][1]) : "",
                    DPB11 = x.Loci.ContainsKey("DPB1") ? ConvertForDisplay(x.Loci["DPB1"][0]) : "",
                    DPB12 = x.Loci.ContainsKey("DPB1") ? ConvertForDisplay(x.Loci["DPB1"][1]) : "",
                    DPA11 = x.Loci.ContainsKey("DPA1") ? ConvertForDisplay(x.Loci["DPA1"][0]) : "",
                    DPA12 = x.Loci.ContainsKey("DPA1") ? ConvertForDisplay(x.Loci["DPA1"][1]) : ""
                })
                .ToList();

            InputGrid.ItemsSource = display;
        }

        private void RefreshResultGridDisplay()
        {
            bool onlySuccess =
                (cbShowOnlySuccessful?.IsChecked == true) &&
                _allResults != null &&
                _allResults.Any(r => r.Success);

            var view = onlySuccess
                ? _allResults.Where(r => r.Success).ToList()
                : _allResults.ToList();

            ResultGrid.ItemsSource = null;
            ResultGrid.ItemsSource = view;
        }

        private void SettingsChanged_RefreshAll(object? sender, RoutedEventArgs e)
        {
            RefreshInputGridDisplay();
            RefreshResultGridDisplay();
            UpdateMismatchMaps();
            UpdateQcReportForCurrentView();
        }

        private void SettingsChanged_RefreshInputGrid(object? sender, RoutedEventArgs e)
        {
            RefreshInputGridDisplay();
            UpdateMismatchMaps();
        }

        private string GetResolutionMode()
        {
            if (rbOneField.IsChecked == true) return "OneField";
            if (rbTwoField.IsChecked == true) return "TwoField";
            return "Raw";
        }

        // ===========================================================
        // INPUT LOAD
        // ===========================================================
        private void UploadCsv_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "CSV files (*.csv)|*.csv" };
            if (dlg.ShowDialog() != true) return;

            _rawInputData = CsvLoader.LoadInput(dlg.FileName);

            RebuildEffectiveInput();

            ImputeStatusText.Text = $"Loaded {_rawInputData.Count} rows";
            ImputeProgressBar.Value = 0;
            ImputePercentText.Text = "0%";
        }

        // ===========================================================
        // IMPUTATION RUN (variants -> collapse by highest FreqDip)
        // ===========================================================
        private async void Run_Click(object sender, RoutedEventArgs e)
        {

            if (!_referenceInitializationComplete)
            {
                MessageBox.Show(
                    "The reference database is not ready."
                    + "\n\nWait for the reference build to finish. "
                    + "If the loading window has closed with an error, "
                    + "restart the application after correcting the reported problem.",
                    "Reference Database Not Ready",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }


            if (_inputData == null || _inputData.Count == 0)
            {
                MessageBox.Show("Load an input CSV first.");
                return;
            }

            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            ApplyGuiSettingsToEngine();

            // A new run is starting.
            // Intermediate results may be displayed until finalization.
            _finalResultsReady = false;

            // ===========================================================
            // ✅ FIX 1: Make sure the ResultGrid is bound to the live collection during run
            // (Your old code only displayed results after the run finished.)
            // ===========================================================
            Dispatcher.Invoke(() =>
            {
                _allResults.Clear();

                _topDiplotypeRows.Clear();

                _topUnphasedGenotypeRows.Clear();

                _unphasedImputedResults.Clear();

                ResultGrid.ItemsSource =
                    _allResults;

                ImputeStatusText.Text =
                    "Imputing...";

                ImputeProgressBar.Value =
                    0;

                ImputePercentText.Text =
                    "0%";
            });

            var worklist = _imputationWorklist ?? _inputData;

            var candidates =
                new List<(
                    string BaseTx,
                    InputRecord TransformedInput,
                    ImputedDisplay Display,
                    ImputationCandidateSet Set)>();

            int total = worklist.Count;
            int done = 0;
            int found = 0;

            bool convertToGGroup = (cbConvertToGGroup?.IsChecked == true);
            string resolutionMode = GetResolutionMode();
            var baseUseLocus = GetUseLocusMap();

            // ✅ Build the Class II null-DRB345 reference once (cached), then reset the audit.
            if (_dataCleaning.NullDrb345Reference == null)
            {
                _dataCleaning.NullDrb345Reference =
                    _refStore.BuildClassIINullReference();
            }



            bool iterativeEnabled = (cbUseIterativeApproach?.IsChecked == true);

            // ✅ Cache run settings for Export "Run Settings"
            _lastRunSettings = BuildRunSettingsSnapshot(baseUseLocus, iterativeEnabled, convertToGGroup, resolutionMode, total);

            // ===========================================================
            // ✅ FIX 2 + FIX 3:
            // - More frequent progress updates (every 25 by default)
            // - Stream results to UI using a buffered flush (avoids UI freeze)
            // ===========================================================
            const int UI_FLUSH_BATCH = 25;        // how many rows to batch before pushing to UI
            const int PROGRESS_BATCH = 25;        // how often to update progress text/bar
            var uiBuffer = new List<ImputedDisplay>(UI_FLUSH_BATCH);

            await Task.Run(() =>
            {
                foreach (var rawInput in worklist)
                {
                    token.ThrowIfCancellationRequested();

                    // Compute per-sample iterative (or non-iterative) result
                    var (
                        set,
                        transformedInput,
                        usedMap,
                        failureReason,
                        ethnicityStrategyUsed)
                    =
                    ImputeOneWithOptionalIterativeFallback(
                        rawInput,
                        resolutionMode,
                        convertToGGroup,
                        baseUseLocus,
                        iterativeEnabled);


                    var res =
                        set.Best;


                    done++;


                    bool success =
                        res != null;


                    if (success)
                    {
                        found++;
                    }

                    var antigen =
                        success &&
                        _antigenService != null
                            ? _antigenService.Calculate(
                                transformedInput,
                                res!)
                            : new AntigenAccuracyResult();

                    string baseTx = _variantToBaseTx.TryGetValue(rawInput.TxID, out var b) ? b : rawInput.TxID;
                    string genesUsed = BuildGenesUsedString(usedMap);

                    var d = new ImputedDisplay
                    {
                        TxID = rawInput.TxID, // variant ID for now; collapsed later to base
                        Ethnicity = transformedInput.Ethnicity,
                        Type = transformedInput.PatType,

                        GenesUsed = genesUsed,

                        A1 = success ? res.H1.Alleles["A"] : "",
                        A2 = success ? res.H2.Alleles["A"] : "",
                        B1 = success ? res.H1.Alleles["B"] : "",
                        B2 = success ? res.H2.Alleles["B"] : "",
                        C1 = success ? res.H1.Alleles["C"] : "",
                        C2 = success ? res.H2.Alleles["C"] : "",
                        DRB11 = success ? res.H1.Alleles["DRB1"] : "",
                        DRB12 = success ? res.H2.Alleles["DRB1"] : "",
                        DRB3451 = success ? res.H1.Alleles["DRB345"] : "",
                        DRB3452 = success ? res.H2.Alleles["DRB345"] : "",
                        DQB11 = success ? res.H1.Alleles["DQB1"] : "",
                        DQB12 = success ? res.H2.Alleles["DQB1"] : "",
                        DQA11 = success ? res.H1.Alleles["DQA1"] : "",
                        DQA12 = success ? res.H2.Alleles["DQA1"] : "",
                        DPB11 = success ? res.H1.Alleles["DPB1"] : "",
                        DPB12 = success ? res.H2.Alleles["DPB1"] : "",
                        DPA11 = success ? res.H1.Alleles["DPA1"] : "",
                        DPA12 = success ? res.H2.Alleles["DPA1"] : "",

                        FreqH1 =
                            success
                                ? res!.FreqH1
                                : 0,


                        FreqH2 =
                            success
                                ? res!.FreqH2
                                : 0,


                        FreqDip =
                            success
                                ? res!.FreqDip
                                : 0,


                        // Sum of the frequencies of the retained Top 15
                        // diplotypes from the winning ethnicity tier.
                        Top15FrequencySum =
                            success
                                ? set.Top15FrequencySum
                                : 0,


                        // Rank-1 frequency divided by the sum of the
                        // Top-15 frequencies, multiplied by 100.
                        TopDiplotypePercentOfTop15 =
                            success
                                ? set.TopDiplotypePercentOfTop15
                                : 0,

                        ShareOfTop15PhasedPercent =
                            success
                                ? set.TopDiplotypePercentOfTop15
                                : 0.0,

                        PhaseShareOfGenotypePercent =
                            success && res != null
                                ? GetPhaseSharePercent(
                                    res,
                                    set,
                                    usedMap)
                                : 0.0,


                        // Sum of the frequencies of all reference-supported
                        // phase configurations for the selected genotype.
                        UnphasedGenotypeFrequency =
                            success
                                ? set.UnphasedGenotypeFrequency
                                : 0,


                        UnphasedCompatibleDiplotypeCount =
                            success
                                ? set.UnphasedCompatibleDiplotypeCount
                                : 0,


                        AntigenCorrectAllPossible =
                            antigen.CorrectAllPossible,


                        AntigenTotalAllPossible =
                            antigen.TotalAllPossible,


                        AntigenAccuracyAllPossible =
                            antigen.AccuracyAllPossible,


                        AntigenCorrectInputObserved =
                            antigen.CorrectInputObserved,


                        AntigenTotalInputObserved =
                            antigen.TotalInputObserved,


                        AntigenAccuracyInputObserved =
                            antigen.AccuracyInputObserved,


                        Mismatch =
                            success
                                ? res!.MismatchCount
                                : 0,

                        Selection = success ? res.FinalSelection : "FAILED",

                        EthnicityStrategyUsed = success
                            ? (res.EthnicityStrategyUsed ?? ethnicityStrategyUsed)
                            : (string.IsNullOrWhiteSpace(ethnicityStrategyUsed) ? "Unknown" : ethnicityStrategyUsed),

                        FailureReason = success
                            ? ""
                            : (string.IsNullOrWhiteSpace(failureReason)
                                ? "Imputation failed (no specific reason was reported)."
                                : failureReason),

                        Success = success
                    };

                    candidates.Add(
                        (
                            baseTx,
                            transformedInput,
                            d,
                            set
                           ));

                    // ✅ Stream into UI buffer
                    uiBuffer.Add(d);

                    // Flush buffer to UI every N rows (or at the very end)
                    bool shouldFlush = (uiBuffer.Count >= UI_FLUSH_BATCH) || (done == total);

                    // ✅ Progress update more frequently (every PROGRESS_BATCH rows)
                    bool shouldProgress = (done == 1) || (done == total) || (done % PROGRESS_BATCH == 0);

                    if (shouldFlush || shouldProgress)
                    {
                        // Snapshot values so closures are safe
                        var flushList = shouldFlush ? uiBuffer.ToList() : null;
                        if (shouldFlush) uiBuffer.Clear();

                        int doneSnap = done;
                        int totalSnap = total;
                        int foundSnap = found;

                        string txSnap = rawInput.TxID;
                        string genesSnap = genesUsed;

                        // Use BeginInvoke so the background thread does not block on the UI thread
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            // ✅ Fix 1: actually add results to the bound ObservableCollection
                            // Only add intermediate results while imputation is running.
                            // Once final results are ready, ignore queued updates.

                            if (flushList != null && !_finalResultsReady)
                            {
                                foreach (var item in flushList)
                                {
                                    _allResults.Add(item);
                                }
                            }

                            if (shouldProgress)
                            {
                                int pct = (int)Math.Round(doneSnap * 100.0 / totalSnap);
                                ImputeProgressBar.Value = pct;
                                ImputePercentText.Text = pct + "%";

                                // ✅ Bonus: show current sample + genes used for debugging iterative mode
                                ImputeStatusText.Text =
                                    $"Imputing... {doneSnap}/{totalSnap} | Found: {foundSnap} | Last: {txSnap} | GenesUsed: {genesSnap}";
                            }
                        }), System.Windows.Threading.DispatcherPriority.Background);
                    }
                }
            }, token);

            // ===========================================================
            // FINALIZE IMPUTATION RESULTS
            // ===========================================================
            //
            // Stop queued UI updates before rebuilding the final
            // one-result-per-sample collection.

            _finalResultsReady = true;

            // Remove intermediate results.
            _allResults.Clear();

            var chosenTransformedByBase = new Dictionary<string, InputRecord>(StringComparer.OrdinalIgnoreCase);

            foreach (
    var group in candidates.GroupBy(
        candidate => candidate.BaseTx,
        StringComparer.OrdinalIgnoreCase))
            {
                // Prefer a successful variant.
                //
                // If several variants succeeded, retain the variant
                // having the highest selected diplotype frequency.
                var best =
                    group
                        .OrderByDescending(
                            candidate =>
                                candidate.Display.Success)
                        .ThenByDescending(
                            candidate =>
                                candidate.Display.FreqDip)
                        .First();


                // Collapse the displayed TxID from a variant identifier,
                // such as Tx123.4, back to the base sample identifier.
                best.Display.TxID =
                    group.Key;


                _allResults.Add(
                    best.Display);


                chosenTransformedByBase[group.Key] =
                    best.TransformedInput;


                // Failed samples have no Top-15 or phase rows.
                if (!best.Display.Success ||
                    best.Set.Best == null)
                {
                    continue;
                }


                // =====================================================
                // TOP 15 ROWS
                // =====================================================
                double phasedTop15FrequencySum =
                    best.Set.Top15.Sum(
                        x => x.FreqDip);

                int rank =
                    1;

                foreach (var diplotype in best.Set.Top15)
                {
                    // =====================================================
                    // Calculate this phased diplotype's contribution to
                    // its corresponding unphased genotype.
                    // =====================================================

                    // =====================================================
                    // Calculate this phased diplotype's contribution to
                    // its corresponding unphased genotype.
                    // =====================================================

                    // ===========================================================
                    // PHASE SHARE WITHIN COMPLETE NINE-LOCUS GENOTYPE
                    // ===========================================================
                    //
                    // Calculate the contribution of this phased diplotype
                    // to its corresponding complete unphased genotype.

                    var activeLoci = _engine.SearchOrder.ToList();

                    string genotypeKey =
                        ImputationEngine.BuildUnphasedKey(
                            diplotype,
                            activeLoci);

                    double genotypeFrequency = 0.0;

                    best.Set.UnphasedFrequencyByKey.TryGetValue(
                        genotypeKey,
                        out genotypeFrequency);

                    double phaseShare =
                        genotypeFrequency > 0.0
                            ? diplotype.FreqDip /
                              genotypeFrequency * 100.0
                            : 0.0;


                    _topDiplotypeRows.Add(
                        new TopDiplotypeExportRow
                        {
                            TxID =
                                group.Key,

                            Ethnicity =
                                best.TransformedInput.Ethnicity,

                            Rank =
                                rank++,

                            Haplotype1 =
                                ImputationEngine.HaplotypeText(
                                    diplotype.H1.Alleles,
                                    _engine.SearchOrder),

                            Haplotype2 =
                                ImputationEngine.HaplotypeText(
                                    diplotype.H2.Alleles,
                                    _engine.SearchOrder),

                            Haplotype1Frequency =
                                diplotype.FreqH1,

                            Haplotype2Frequency =
                                diplotype.FreqH2,

                            DiplotypeFrequency =
                                diplotype.FreqDip,

                            // IMPORTANT:
                            // Calculate the percentage for this diplotype,
                            // rather than repeating the rank-1 percentage.
                            PercentOfTop15 =
                                phasedTop15FrequencySum > 0
                                    ? diplotype.FreqDip /
                                      phasedTop15FrequencySum *
                                      100.0
                                    : 0.0,

                            PhaseShareOfGenotypePercent = phaseShare,

                            MismatchCount =
                                diplotype.MismatchCount,

                            EthnicityStrategyUsed =
                                best.Display
                                    .EthnicityStrategyUsed
                        });
                }


                // =====================================================
                // TOP 15 INDEPENDENTLY RANKED UNPHASED GENOTYPES
                // =====================================================
                double top15UnphasedFrequencySum =
                    best.Set.Top15Unphased.Sum(
                        x => x.UnphasedGenotypeFrequency);

                foreach (var genotype in best.Set.Top15Unphased)
                {
                    DiplotypeResult? representative =
                        genotype.RepresentativeDiplotype;

                    _topUnphasedGenotypeRows.Add(
                        new TopUnphasedGenotypeExportRow
                        {
                            TxID =
                                group.Key,

                            Ethnicity =
                                best.TransformedInput.Ethnicity,

                            Rank =
                                genotype.Rank,

                            UnphasedGenotype =
                                genotype.UnphasedGenotype,

                            UnphasedGenotypeFrequency =
                                genotype.UnphasedGenotypeFrequency,

                            PercentOfTop15 =
                                top15UnphasedFrequencySum > 0
                                    ? genotype.UnphasedGenotypeFrequency /
                                      top15UnphasedFrequencySum *
                                      100.0
                                    : 0.0,

                            LeadingPhaseSharePercent =
                                genotype.LeadingPhaseSharePercent,

                            CompatiblePhasedDiplotypeCount =
                                genotype.CompatiblePhasedDiplotypeCount,

                            RepresentativeHaplotype1 =
                                representative == null
                                    ? ""
                                    : ImputationEngine.HaplotypeText(
                                        representative.H1.Alleles,
                                        _engine.SearchOrder),

                            RepresentativeHaplotype2 =
                                representative == null
                                    ? ""
                                    : ImputationEngine.HaplotypeText(
                                        representative.H2.Alleles,
                                        _engine.SearchOrder),

                            RepresentativeDiplotypeFrequency =
                                representative?.FreqDip ?? 0.0,

                            MismatchCount =
                                representative?.MismatchCount ?? 0,

                            EthnicityStrategyUsed =
                                best.Display
                                    .EthnicityStrategyUsed
                        });

                }

                // =====================================================
                // RANK-1 UNPHASED IMPUTED OUTPUT
                // =====================================================
                UnphasedGenotypeResult? bestUnphased =
                    best.Set.BestUnphased;

                DiplotypeResult? unphasedRepresentative =
                    bestUnphased?.RepresentativeDiplotype;

                if (bestUnphased != null &&
                    unphasedRepresentative != null)
                {
                    _unphasedImputedResults.Add(
                        BuildUnphasedImputedDisplay(
                            baseTxId:
                                group.Key,

                            transformedInput:
                                best.TransformedInput,

                            representative:
                                unphasedRepresentative,

                            genotype:
                                bestUnphased,

                            phasedDisplay:
                                best.Display));
                }
            }

            // ===========================================================
            // FULLY HARMONIZED INPUT FOR MISMATCH REVIEW
            // ===========================================================
            //
            // Preserve all nine loci for comparison, even when
            // iterative imputation used fewer loci.
            //
            // This does not change the imputation search itself.

            var comparisonUseLocus =
                _engine.SearchOrder.ToDictionary(
                    locus => locus,
                    locus => true,
                    StringComparer.OrdinalIgnoreCase);

            // Build a separate QC baseline at full molecular resolution.
            // Do not use OneField, TwoField, or optional G-group reduction.
            // Keep all nine loci enabled for the harmonization pass.
            _serologyQcBaseline = _inputData
                .Select(r => _dataCleaning.TransformRecord(
                    r, "Raw", false, comparisonUseLocus))
                .ToList();

            _lastTransformedInputs = _inputData
                .Select(r =>
                    _dataCleaning.TransformRecord(
                        r,
                        resolutionMode,
                        convertToGGroup,
                        comparisonUseLocus))
                .ToList();

            _lastRunSettings["Drb345ReferenceCorrections"] =
            _dataCleaning.Drb345CorrectedTxIds.Count.ToString();

            // ✅ NEW: build per-sample cleaning audit and attach a right-side summary.
            var cleaningAudit = BuildCleaningAudit();
            foreach (var disp in _allResults)
            {
                disp.CleaningSummary =
                    cleaningAudit.TryGetValue(disp.TxID, out var notes) && notes.Count > 0
                        ? string.Join(" | ", notes)
                        : "";
            }

            UpdateQcReportForCurrentView();
            RefreshResultGridDisplay();
            RefreshInputGridDisplay();
            UpdateMismatchMaps();

            ImputeProgressBar.Value =
                100;

            ImputePercentText.Text =
                "100%";

            ImputeStatusText.Text =
                $"Imputation complete. " +
                $"{_allResults.Count(x => x.Success)} of " +
                $"{_allResults.Count} samples succeeded.";
        }

        // ===========================================================
        // PHASE SHARE WITHIN COMPLETE NINE-LOCUS GENOTYPE
        // ===========================================================
        //
        // Calculates the percentage of a complete unphased
        // genotype's frequency contributed by one phased diplotype.
        //
        // The usedMap parameter is retained for compatibility
        // with existing method calls.
        //
        // All nine loci are used for genotype identification.

        private double GetPhaseSharePercent(
            DiplotypeResult diplotype,
            ImputationCandidateSet set,
            Dictionary<string, bool> usedMap)
        {
            var activeLoci = _engine.SearchOrder.ToList();

            string genotypeKey =
                ImputationEngine.BuildUnphasedKey(
                    diplotype,
                    activeLoci);

            if (!set.UnphasedFrequencyByKey.TryGetValue(
                    genotypeKey,
                    out double genotypeFrequency))
            {
                return 0.0;
            }

            if (genotypeFrequency <= 0.0)
            {
                return 0.0;
            }

            return diplotype.FreqDip /
                   genotypeFrequency * 100.0;
        }

        private ImputedDisplay BuildUnphasedImputedDisplay(
            string baseTxId,
                InputRecord transformedInput,
                DiplotypeResult representative,
                UnphasedGenotypeResult genotype,
                ImputedDisplay phasedDisplay)
        {
            var antigen =
                _antigenService != null
                    ? _antigenService.Calculate(
                        transformedInput,
                        representative)
                    : new AntigenAccuracyResult();

            string GetAllele(
                Haplotype haplotype,
                string locus)
            {
                return haplotype.Alleles.TryGetValue(
                    locus,
                    out string? allele)
                        ? allele
                        : "";
            }

            return new ImputedDisplay
            {
                TxID =
                    baseTxId,

                Ethnicity =
                    transformedInput.Ethnicity,

                Type =
                    transformedInput.PatType,

                GenesUsed =
                    phasedDisplay.GenesUsed,

                A1 =
                    GetAllele(
                        representative.H1,
                        "A"),

                A2 =
                    GetAllele(
                        representative.H2,
                        "A"),

                B1 =
                    GetAllele(
                        representative.H1,
                        "B"),

                B2 =
                    GetAllele(
                        representative.H2,
                        "B"),

                C1 =
                    GetAllele(
                        representative.H1,
                        "C"),

                C2 =
                    GetAllele(
                        representative.H2,
                        "C"),

                DRB11 =
                    GetAllele(
                        representative.H1,
                        "DRB1"),

                DRB12 =
                    GetAllele(
                        representative.H2,
                        "DRB1"),

                DRB3451 =
                    GetAllele(
                        representative.H1,
                        "DRB345"),

                DRB3452 =
                    GetAllele(
                        representative.H2,
                        "DRB345"),

                DQB11 =
                    GetAllele(
                        representative.H1,
                        "DQB1"),

                DQB12 =
                    GetAllele(
                        representative.H2,
                        "DQB1"),

                DQA11 =
                    GetAllele(
                        representative.H1,
                        "DQA1"),

                DQA12 =
                    GetAllele(
                        representative.H2,
                        "DQA1"),

                DPB11 =
                    GetAllele(
                        representative.H1,
                        "DPB1"),

                DPB12 =
                    GetAllele(
                        representative.H2,
                        "DPB1"),

                DPA11 =
                    GetAllele(
                        representative.H1,
                        "DPA1"),

                DPA12 =
                    GetAllele(
                        representative.H2,
                        "DPA1"),

                FreqH1 =
                    representative.FreqH1,

                FreqH2 =
                    representative.FreqH2,

                FreqDip =
                    representative.FreqDip,

                // This remains the phased Top-15 sum because the
                // property already exists in the original display model.
                // =====================================================
                // UNPHASED RESULT FREQUENCY AND PERCENTAGE METRICS
                // =====================================================

                // This legacy property describes the phased Top-15 sum.
                // Do not copy the phased value into an unphased result.
                Top15FrequencySum = 0.0,

                // Legacy phased percentage.
                // Not applicable to this independently ranked result.
                TopDiplotypePercentOfTop15 = 0.0,

                // Rank-1 unphased genotype's share of the
                // independently ranked Top-15 unphased genotypes.
                ShareOfTop15UnphasedPercent =
                    genotype.PercentOfTop15Unphased,

                // Highest-frequency compatible phase's contribution
                // to the selected unphased genotype.
                LeadingPhaseSharePercent =
                    genotype.LeadingPhaseSharePercent,

                // The displayed allele arrangement is the representative
                // phased diplotype of this unphased genotype.
                PhaseShareOfGenotypePercent =
                    genotype.LeadingPhaseSharePercent,

                // Independently aggregated unphased frequency.
                UnphasedGenotypeFrequency =
                    genotype.UnphasedGenotypeFrequency,

                UnphasedCompatibleDiplotypeCount =
                    genotype.CompatiblePhasedDiplotypeCount,

                AntigenCorrectAllPossible =
                    antigen.CorrectAllPossible,

                AntigenTotalAllPossible =
                    antigen.TotalAllPossible,

                AntigenAccuracyAllPossible =
                    antigen.AccuracyAllPossible,

                AntigenCorrectInputObserved =
                    antigen.CorrectInputObserved,

                AntigenTotalInputObserved =
                    antigen.TotalInputObserved,

                AntigenAccuracyInputObserved =
                    antigen.AccuracyInputObserved,

                Mismatch =
                    representative.MismatchCount,

                Selection =
                    "rank-1 unphased genotype; " +
                    "highest-frequency compatible phase shown",

                EthnicityStrategyUsed =
                    phasedDisplay.EthnicityStrategyUsed,

                FailureReason =
                    "",

                Success =
                    true,

                CleaningSummary =
                    phasedDisplay.CleaningSummary
            };
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            _cts?.Cancel();
        }

        // ✅ NEW: Collects every cleaning action applied to each sample, keyed by BASE TxID.
        private Dictionary<string, List<string>> BuildCleaningAudit()
        {
            var audit = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            void Add(string baseTx, string note)
            {
                if (string.IsNullOrWhiteSpace(baseTx) || string.IsNullOrWhiteSpace(note)) return;
                if (!audit.TryGetValue(baseTx, out var list))
                {
                    list = new List<string>();
                    audit[baseTx] = list;
                }
                if (!list.Contains(note)) list.Add(note);
            }

            // 1) Read-time notes captured by CsvLoader (allele fixes + DRB345 handling).
            if (_rawInputData != null)
            {
                foreach (var r in _rawInputData)
                {
                    if (r.CleaningNotes == null) continue;
                    foreach (var n in r.CleaningNotes)
                        Add(r.TxID, n);
                }
            }

            // 2) Reference-based DRB345 null corrections (keyed by transformed/variant TxID).
            foreach (var kv in _dataCleaning.Drb345CorrectionReasons)
            {
                string variantTx = kv.Key;
                string baseTx = _variantToBaseTx.TryGetValue(variantTx, out var b) ? b : variantTx;
                Add(baseTx, kv.Value);
            }

            return audit;
        }

        // ===========================================================
        // ENGINE SETTINGS (safe lookup for optional controls)
        // ===========================================================
        private void ApplyGuiSettingsToEngine()
        {
            if (rbOneField.IsChecked == true) _engine.InputResolutionMode = "OneField";
            else if (rbTwoField.IsChecked == true) _engine.InputResolutionMode = "TwoField";
            else _engine.InputResolutionMode = "Raw";

            // Safe: may not exist depending on XAML version
            var rbMustMatch = FindName("rbMustMatch") as RadioButton;
            _engine.MustMatchInput = (rbMustMatch?.IsChecked == true);

            var tbTopHaps = FindName("tbTopHaps") as TextBox;
            if (tbTopHaps != null && int.TryParse(tbTopHaps.Text.Trim(), out int topN) && topN > 0)
                _engine.MaxHaplotypes = topN;
            else
                _engine.MaxHaplotypes = 1000000;

            _engine.UseLocus["A"] = cbA.IsChecked == true;
            _engine.UseLocus["B"] = cbB.IsChecked == true;
            _engine.UseLocus["C"] = cbC.IsChecked == true;
            _engine.UseLocus["DRB1"] = cbDRB1.IsChecked == true;
            _engine.UseLocus["DRB345"] = cbDRB345.IsChecked == true;
            _engine.UseLocus["DQB1"] = cbDQB1.IsChecked == true;
            _engine.UseLocus["DQA1"] = cbDQA1.IsChecked == true;
            _engine.UseLocus["DPB1"] = cbDPB1.IsChecked == true;
            _engine.UseLocus["DPA1"] = cbDPA1.IsChecked == true;

            var orderMap = new Dictionary<string, int>
            {
                { "A", (int)(ddA.SelectedItem ?? 1) },
                { "B", (int)(ddB.SelectedItem ?? 2) },
                { "C", (int)(ddC.SelectedItem ?? 5) },
                { "DRB1", (int)(ddDRB1.SelectedItem ?? 3) },
                { "DRB345", (int)(ddDRB345.SelectedItem ?? 7) },
                { "DQB1", (int)(ddDQB1.SelectedItem ?? 4) },
                { "DQA1", (int)(ddDQA1.SelectedItem ?? 6) },
                { "DPB1", (int)(ddDPB1.SelectedItem ?? 8) },
                { "DPA1", (int)(ddDPA1.SelectedItem ?? 9) }
            };

            _engine.SearchOrder = orderMap
                .OrderBy(kv => kv.Value)
                .Select(kv => kv.Key)
                .ToList();
        }

        private Dictionary<string, bool> GetUseLocusMap()
        {
            return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                { "A", cbA.IsChecked == true },
                { "B", cbB.IsChecked == true },
                { "C", cbC.IsChecked == true },
                { "DRB1", cbDRB1.IsChecked == true },
                { "DRB345", cbDRB345.IsChecked == true },
                { "DQB1", cbDQB1.IsChecked == true },
                { "DQA1", cbDQA1.IsChecked == true },
                { "DPB1", cbDPB1.IsChecked == true },
                { "DPA1", cbDPA1.IsChecked == true }
            };
        }

        // ===========================================================
        // ✅ ITERATIVE IMPUTATION HELPERS
        // ===========================================================
        // Build a per-sample use map that only includes loci that are enabled in UI AND have any data for that sample.
        private Dictionary<string, bool> BuildPerSampleUseLocusMap(InputRecord rec, Dictionary<string, bool> baseUseLocus)
        {
            var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            foreach (var kv in baseUseLocus)
            {
                string locus = kv.Key;
                bool enabled = kv.Value;

                bool hasData = false;
                if (rec != null && rec.Loci != null && rec.Loci.TryGetValue(locus, out var arr) && arr != null)
                {
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(arr[i]))
                        {
                            hasData = true;
                            break;
                        }
                    }
                }

                map[locus] = enabled && hasData;
            }

            return map;
        }

        // Convert a use map to a consistent string, ordered by the engine's current SearchOrder.
        private string BuildGenesUsedString(Dictionary<string, bool> useMap)
        {
            if (useMap == null) return "";

            var order = _engine?.SearchOrder ?? new List<string>();
            var used = new List<string>();

            // Add in search order first
            foreach (var locus in order)
            {
                if (useMap.TryGetValue(locus, out bool on) && on)
                    used.Add(locus);
            }

            // Add any remaining keys not in SearchOrder (just in case)
            foreach (var kv in useMap)
            {
                if (kv.Value && !used.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                    used.Add(kv.Key);
            }

            return string.Join(",", used);
        }

        // Run ProcessCandidateSet with a temporary UseLocus override.
        //
        // This preserves the engine's per-sample iterative behavior
        // while returning:
        //   - rank 1
        //   - Top 15
        //   - compatible phased alternatives
        private ImputationCandidateSet
            ProcessSingleWithUseLocusOverride(
                InputRecord transformedInput,
                Dictionary<string, bool> attemptUseMap,
                out string failureReason,
                out string ethnicityStrategyUsed)
        {
            lock (_engineLock)
            {
                var savedUseLocus =
                    _engine.UseLocus;

                try
                {
                    _engine.UseLocus =
                        new Dictionary<string, bool>(
                            attemptUseMap,
                            StringComparer.OrdinalIgnoreCase);


                    return _engine.ProcessCandidateSet(
                        transformedInput,
                        out failureReason,
                        out ethnicityStrategyUsed);
                }
                finally
                {
                    _engine.UseLocus =
                        savedUseLocus;
                }
            }
        }

        // One sample:
        //
        // If iterative mode is off, run once.
        //
        // If iterative mode is on, progressively remove loci from
        // the end of SearchOrder until imputation succeeds or only
        // the first three search-order positions remain.
        private (
            ImputationCandidateSet Set,
            InputRecord TransformedInput,
            Dictionary<string, bool> UsedMap,
            string FailureReason,
            string EthnicityStrategyUsed)
        ImputeOneWithOptionalIterativeFallback(
            InputRecord rawInput,
            string resolutionMode,
            bool convertToGGroup,
            Dictionary<string, bool> baseUseLocus,
            bool iterativeEnabled)
        {
            var currentUse =
                BuildPerSampleUseLocusMap(
                    rawInput,
                    baseUseLocus);


            InputRecord transformed =
                _dataCleaning.TransformRecord(
                    rawInput,
                    resolutionMode,
                    convertToGGroup,
                    currentUse);


            string failureReason;
            string ethnicityStrategyUsed;


            // =====================================================
            // NON-ITERATIVE MODE
            // =====================================================
            if (!iterativeEnabled)
            {
                var setOnce =
                    ProcessSingleWithUseLocusOverride(
                        transformed,
                        currentUse,
                        out failureReason,
                        out ethnicityStrategyUsed);


                return (
                    setOnce,
                    transformed,
                    new Dictionary<string, bool>(
                        currentUse,
                        StringComparer.OrdinalIgnoreCase),
                    failureReason,
                    ethnicityStrategyUsed);
            }


            // =====================================================
            // ITERATIVE MODE: INITIAL ATTEMPT
            // =====================================================
            var set =
                ProcessSingleWithUseLocusOverride(
                    transformed,
                    currentUse,
                    out failureReason,
                    out ethnicityStrategyUsed);


            if (set.Best != null)
            {
                return (
                    set,
                    transformed,
                    new Dictionary<string, bool>(
                        currentUse,
                        StringComparer.OrdinalIgnoreCase),
                    failureReason,
                    ethnicityStrategyUsed);
            }


            string lastFailureReason =
                failureReason;

            string lastEthnicityStrategy =
                ethnicityStrategyUsed;


            var order =
                _engine.SearchOrder.ToList();


            // Preserve the existing branch behavior:
            // never remove the first three positions in SearchOrder.
            const int MIN_SEARCH_ORDER_POSITIONS_TO_KEEP =
                3;


            for (
                int index = order.Count - 1;
                index >= MIN_SEARCH_ORDER_POSITIONS_TO_KEEP;
                index--)
            {
                string locusToDrop =
                    order[index];


                if (!currentUse.TryGetValue(
                        locusToDrop,
                        out bool currentlyEnabled)
                    ||
                    !currentlyEnabled)
                {
                    continue;
                }


                // Disable this locus for the next attempt.
                currentUse[locusToDrop] =
                    false;


                // Re-transform the original record using the revised
                // per-sample locus map.
                transformed =
                    _dataCleaning.TransformRecord(
                        rawInput,
                        resolutionMode,
                        convertToGGroup,
                        currentUse);


                set =
                    ProcessSingleWithUseLocusOverride(
                        transformed,
                        currentUse,
                        out failureReason,
                        out ethnicityStrategyUsed);


                lastFailureReason =
                    failureReason;

                lastEthnicityStrategy =
                    ethnicityStrategyUsed;


                if (set.Best != null)
                {
                    return (
                        set,
                        transformed,
                        new Dictionary<string, bool>(
                            currentUse,
                            StringComparer.OrdinalIgnoreCase),
                        failureReason,
                        ethnicityStrategyUsed);
                }
            }


            string summary =
                (
                    string.IsNullOrWhiteSpace(
                        lastFailureReason)
                        ? "Imputation failed."
                        : lastFailureReason
                )
                +
                " Iterative fallback removed loci down to " +
                "the top 3 search-order positions without success.";


            return (
                new ImputationCandidateSet(),
                transformed,
                new Dictionary<string, bool>(
                    currentUse,
                    StringComparer.OrdinalIgnoreCase),
                summary,
                lastEthnicityStrategy);
        }

        // Snapshot settings used for the run (written into Export "Run Settings" tab)
        private Dictionary<string, string> BuildRunSettingsSnapshot(
            Dictionary<string, bool> baseUseLocus,
            bool iterativeEnabled,
            bool convertToGGroup,
            string resolutionMode,
            int worklistCount)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            d["RunTimestamp"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            d["InputType"] = (rbSerological.IsChecked == true) ? "Serological" : "Molecular";
            d["ResolutionMode"] = resolutionMode;
            d["ConvertToGGroup"] = convertToGGroup.ToString();
            d["UseIterativeApproach"] = iterativeEnabled.ToString();
            d["MustMatchInput"] = _engine.MustMatchInput.ToString();
            d["MaxHaplotypes"] = _engine.MaxHaplotypes.ToString();
            d["SearchOrder"] = string.Join(" > ", _engine.SearchOrder);


            // ===========================================================
            // COMPLETE UNPHASED GENOTYPE RANKING DOCUMENTATION
            // ===========================================================

            d["UnphasedGenotypeDefinition"] =
                "Complete nine-locus genotype";

            d["UnphasedGenotypeLoci"] =
                "A,B,C,DRB1,DRB345,DQA1,DQB1,DPA1,DPB1";

            d["UnphasedFrequencyCalculation"] =
                "Sum of eligible phased diplotype frequency weights " +
                "sharing identical unordered allele pairs at all nine loci";

            d["UnphasedRankingMethod"] =
                "Descending aggregated genotype frequency";

            d["UnphasedTopN"] = "15";

            d["PhasedTopN"] = "15";

            d["DiplotypeFrequencyFormula"] =
                "Haplotype1Frequency * Haplotype2Frequency";


            d["LociEnabled_UI"] = string.Join(",", baseUseLocus.Where(kv => kv.Value).Select(kv => kv.Key));
            d["WorklistCount"] = worklistCount.ToString();

            // If the textbox exists, record it too
            var tbTopHaps = FindName("tbTopHaps") as TextBox;
            d["tbTopHaps_TextBoxValue"] = tbTopHaps?.Text ?? "(not present)";

            return d;
        }

        private void InitSearchOrderDropdowns()
        {
            var nums = Enumerable.Range(1, 9).ToList();
            ddA.ItemsSource = nums;
            ddB.ItemsSource = nums;
            ddC.ItemsSource = nums;
            ddDRB1.ItemsSource = nums;
            ddDRB345.ItemsSource = nums;
            ddDQB1.ItemsSource = nums;
            ddDQA1.ItemsSource = nums;
            ddDPB1.ItemsSource = nums;
            ddDPA1.ItemsSource = nums;

            ddA.SelectedItem = 1;
            ddB.SelectedItem = 2;
            ddC.SelectedItem = 5;
            ddDRB1.SelectedItem = 3;
            ddDRB345.SelectedItem = 7;
            ddDQB1.SelectedItem = 4;
            ddDQA1.SelectedItem = 6;
            ddDPB1.SelectedItem = 8;
            ddDPA1.SelectedItem = 9;
        }

        // ===========================================================
        // QC
        // ===========================================================
        private void UpdateQcReportForCurrentView()
        {
            if (_inputData == null || _inputData.Count == 0) return;
            if (_allResults == null || _allResults.Count == 0) return;

            bool onlySuccess = (cbShowOnlySuccessful?.IsChecked == true);

            int n = Math.Min(_inputData.Count, _allResults.Count);
            if (_lastTransformedInputs != null && _lastTransformedInputs.Count > 0)
                n = Math.Min(n, _lastTransformedInputs.Count);

            var idx = Enumerable.Range(0, n)
                .Where(i => !onlySuccess || _allResults[i].Success)
                .ToList();

            var rawSubset = idx.Select(i => _inputData[i]).ToList();

            var transformedSubset = (_lastTransformedInputs != null && _lastTransformedInputs.Count >= n)
                ? idx.Select(i => _lastTransformedInputs[i]).ToList()
                : new List<InputRecord>();

            var resultsSubset = idx.Select(i => _allResults[i]).ToList();

            var serologySubset = (_serologyQcBaseline.Count >= n)
                ? idx.Select(i => _serologyQcBaseline[i]).ToList()
                : new List<InputRecord>();

            var unphasedLookup = _unphasedImputedResults
    .GroupBy(
        x => x.TxID,
        StringComparer.OrdinalIgnoreCase)
    .ToDictionary(
        x => x.Key,
        x => new Queue<ImputedDisplay>(x),
        StringComparer.OrdinalIgnoreCase);

            var unphasedSubset = new List<ImputedDisplay>();

            foreach (var phased in resultsSubset)
            {
                if (phased.Success &&
                    unphasedLookup.TryGetValue(
                        phased.TxID,
                        out var queue) &&
                    queue.Count > 0)
                {
                    unphasedSubset.Add(queue.Dequeue());
                }
                else
                {
                    unphasedSubset.Add(
                        new ImputedDisplay
                        {
                            TxID = phased.TxID,
                            Success = false
                        });
                }
            }

            string qc = _qcService.GenerateQCReport(
                rawInput: rawSubset,
                transformedInput: transformedSubset,
                phasedResults: resultsSubset,
                unphasedResults: unphasedSubset,
                resolutionMode: GetResolutionMode(),
                serologyBaseline: serologySubset
            );
            _standardizedQcReport = StandardizeQcReport(qc);

            Dispatcher.Invoke(() =>
            {
                QcReportTextBox.Text =
                    FormatQcForDisplay(_standardizedQcReport);
            });
        }

        private string StandardizeQcReport(string report)
        {
            var output = new System.Collections.Generic.List<string>();

            string[] lines = report.Split(
                new[] { "\r\n", "\n" },
                StringSplitOptions.None);

            string successLine = "";
            string modificationLine = "";

            bool inGGroup = false;
            bool skipOldGGroupSummary = false;
            bool skipTwoFieldNotes = false;
            bool inStrictSerology = false;

            foreach (string original in lines)
            {
                string line = original.Trim();

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                // Remove decorative separator lines.

                if (line.All(c => c == '='))
                    continue;

                // Capture run-level statistics.

                if (line.StartsWith(
                    "Successful:",
                    StringComparison.OrdinalIgnoreCase))
                {
                    successLine = line;
                    continue;
                }

                if (line.StartsWith(
                    "Modified:",
                    StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(modificationLine))
                        modificationLine = line;

                    continue;
                }

                if (line.StartsWith(
                    "IMPUTATION SUCCESS RATE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (line.StartsWith(
                    "INPUT MODIFICATION",
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Standardize major section headings.

                if (line.StartsWith(
                    "ONE-FIELD CONCORDANCE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    inGGroup = false;
                    skipOldGGroupSummary = false;
                    skipTwoFieldNotes = false;

                    output.Add("");
                    output.Add("ONE-FIELD CONCORDANCE");
                    continue;
                }

                if (line.StartsWith(
                    "G-GROUP CONCORDANCE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    inGGroup = true;
                    skipOldGGroupSummary = false;
                    skipTwoFieldNotes = false;

                    output.Add("");
                    output.Add("G-GROUP CONCORDANCE");
                    output.Add("");
                    output.Add(
                        "ALLELE LEVEL CONCORDANCE (BASELINE vs IMPUTED)");
                    output.Add("Locus\tPhased\tUnphased");

                    continue;
                }

                if (line.StartsWith(
                    "STRICT TWO-FIELD CONCORDANCE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    inGGroup = false;
                    skipOldGGroupSummary = false;
                    skipTwoFieldNotes = true;

                    output.Add("");
                    output.Add("TWO-FIELD CONCORDANCE");
                    continue;
                }

                if (line.Equals(
                    "SEROLOGICAL CONCORDANCE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    inGGroup = false;
                    skipOldGGroupSummary = false;
                    skipTwoFieldNotes = false;

                    output.Add("");
                    output.Add("SEROLOGICAL CONCORDANCE");
                    continue;
                }

                // Remove the original two-field explanatory notes.

                if (skipTwoFieldNotes &&
                    (line.StartsWith("NOTE:") ||
                     line.StartsWith("Those one-field alleles")))
                {
                    continue;
                }

                // Remove the redundant G-group ALL LOCI table.

                if (inGGroup &&
                    line.StartsWith(
                        "SAMPLE LEVEL G-GROUP CONCORDANCE " +
                        "(Exact G-Group Match",
                        StringComparison.OrdinalIgnoreCase))
                {
                    skipOldGGroupSummary = true;
                    continue;
                }

                if (skipOldGGroupSummary)
                {
                    if (line.StartsWith(
                        "SAMPLE LEVEL G-GROUP CONCORDANCE " +
                        "(LOCUS COMBINATIONS)",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        skipOldGGroupSummary = false;

                        output.Add("");
                        output.Add(
                            "SAMPLE LEVEL CONCORDANCE (LOCUS COMBINATIONS)");

                        continue;
                    }

                    continue;
                }

                // Standardize serological table headings.

                if (line.Equals(
                    "ALLELE LEVEL SEROLOGICAL CONCORDANCE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    output.Add("");
                    output.Add(
                        "ALLELE LEVEL CONCORDANCE " +
                        "(BASELINE SEROLOGICAL EQUIVALENT " +
                        "vs IMPUTED SEROLOGICAL EQUIVALENT)");

                    continue;
                }

                if (line.Equals(
                    "SAMPLE LEVEL SEROLOGICAL CONCORDANCE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    output.Add("");
                    output.Add(
                        "SAMPLE LEVEL CONCORDANCE " +
                        "(BASELINE SEROLOGICAL EQUIVALENT " +
                        "vs IMPUTED SEROLOGICAL EQUIVALENT)");

                    continue;
                }

                // Standardize G-group sample-level heading.

                if (line.StartsWith(
                    "SAMPLE LEVEL G-GROUP CONCORDANCE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    output.Add("");
                    output.Add(
                        "SAMPLE LEVEL CONCORDANCE (LOCUS COMBINATIONS)");

                    continue;
                }

                // Match the fixed-format QC layout in both UI and Excel.
                if (line.Equals("SAMPLE LEVEL STRICT SEROLOGICAL CONCORDANCE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    inStrictSerology = true;
                    output.Add("");
                    output.Add(line);
                    continue;
                }
                if (line.Equals("SEROLOGICAL COMPARISON COVERAGE",
                    StringComparison.OrdinalIgnoreCase))
                {
                    inStrictSerology = false;
                    output.Add("");
                    output.Add(line);
                    continue;
                }
                // Add spacing before table headings.

                if (line.StartsWith(
                    "ALLELE LEVEL CONCORDANCE",
                    StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith(
                        "SAMPLE LEVEL CONCORDANCE",
                        StringComparison.OrdinalIgnoreCase))
                {
                    output.Add("");
                }

                output.Add(line);
            }

            // Build the final report with run-level statistics first.

            var final = new System.Collections.Generic.List<string>();

            final.Add("IMPUTATION SUCCESS RATE");
            final.Add(successLine);
            final.Add("");

            final.Add("INPUT MODIFICATION (RAW TO G-GROUP BASELINE)");
            final.Add(modificationLine);

            final.AddRange(output);

            return string.Join(
                Environment.NewLine,
                final);
        }

        private string FormatQcForDisplay(string report)
        {
            var sb = new System.Text.StringBuilder();

            string[] lines = report.Split(
                new[] { "\r\n", "\n" },
                StringSplitOptions.None);

            const int labelWidth = 49;
            const int valueWidth = 24;

            foreach (string original in lines)
            {
                string line = original.Trim();

                if (string.IsNullOrWhiteSpace(line))
                {
                    sb.AppendLine();
                    continue;
                }

                string[] fields = line.Split('\t');

                if (fields.Length == 3)
                {
                    string label = fields[0].Trim();
                    string phased = fields[1].Trim();
                    string unphased = fields[2].Trim();

                    sb.AppendLine(
                        label.PadRight(labelWidth) +
                        phased.PadRight(valueWidth) +
                        unphased);
                }
                else
                {
                    sb.AppendLine(line);
                }
            }

            return sb.ToString().TrimEnd();
        }


        // ===========================================================
        // MISMATCH MAP COMPUTATION + RED HIGHLIGHT SUPPORT (SINGLE COPY ONLY)
        // ===========================================================
        public bool IsInputMismatch(string txid, string prop)
            => _inputMismatchMap.TryGetValue($"{txid}|{prop}", out var m) && m;

        public bool IsResultMismatch(string txid, string prop)
            => _resultMismatchMap.TryGetValue($"{txid}|{prop}", out var m) && m;

        private void InputGrid_AutoGeneratingColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
        {
            if (!IsAlleleProperty(e.PropertyName)) return;
            e.Column.CellStyle = BuildCellStyleForColumn(true, e.PropertyName);
        }

        private void ResultGrid_AutoGeneratingColumn(
            object sender,
            DataGridAutoGeneratingColumnEventArgs e)
        {


            // Manuscript release: hide unwanted result columns.
            var hiddenColumns = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase)
        {
            "TopDiplotypePercentOfTop15",
            "PhaseShareOfGenotypePercent",
            "UnphasedGenotypeFrequency",
            "UnphasedCompatibleDiplotypeCount",
            "LeadingPhaseSharePercent",
            "ShareOfTop15PhasedPercent",
            "ShareOfTop15UnphasedPercent",
            "AntigenCorrectAllPossible",
            "AntigenTotalAllPossible",
            "AntigenAccuracyAllPossible",
            "AntigenCorrectInputObserved",
            "AntigenTotalInputObserved",
            "AntigenAccuracyInputObserved"
        };

            if (hiddenColumns.Contains(e.PropertyName))
            {
                e.Cancel = true;
                return;
            }

            // Preserve existing allele mismatch highlighting.
            if (IsAlleleProperty(e.PropertyName))
            {
                e.Column.CellStyle =
                    BuildCellStyleForColumn(false, e.PropertyName);

                return;
            }

            // Match Excel scientific notation:
            // Four significant figures.
            var frequencyColumns = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase)
            {
                "FreqH1",
                "FreqH2",
                "FreqDip",
                "Top15FrequencySum"
            };

            // Match Excel percentage formatting:
            // Two decimal places.
            var percentageColumns = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase)
            {
                "ShareOfTop15PhasedPercent",
                "ShareOfTop15UnphasedPercent"
            };

            if (e.Column is DataGridTextColumn textColumn)
            {
                if (frequencyColumns.Contains(e.PropertyName))
                {
                    textColumn.Binding = new Binding(e.PropertyName)
                    {
                        StringFormat = "0.000E+00"
                    };
                }
                else if (percentageColumns.Contains(e.PropertyName))
                {
                    textColumn.Binding = new Binding(e.PropertyName)
                    {
                        StringFormat = "0.00"
                    };
                }
            }
        }

        private Style BuildCellStyleForColumn(bool isInput, string propertyName)
        {
            var style = new Style(typeof(DataGridCell));
            style.Setters.Add(new Setter(DataGridCell.ForegroundProperty, Brushes.Black));

            var binding = new Binding("TxID")
            {
                Converter = isInput ? (IValueConverter)_inputBrushConverter : (IValueConverter)_resultBrushConverter,
                ConverterParameter = propertyName
            };

            style.Setters.Add(new Setter(DataGridCell.ForegroundProperty, binding));
            return style;
        }

        private bool IsAlleleProperty(string prop)
        {
            return prop is
                "A1" or "A2" or
                "B1" or "B2" or
                "C1" or "C2" or
                "DRB11" or "DRB12" or
                "DRB3451" or "DRB3452" or
                "DQB11" or "DQB12" or
                "DQA11" or "DQA12" or
                "DPB11" or "DPB12" or
                "DPA11" or "DPA12";
        }

        private void UpdateMismatchMaps()
        {
            _inputMismatchMap.Clear();
            _resultMismatchMap.Clear();

            if (InputGrid.ItemsSource == null || ResultGrid.ItemsSource == null)
                return;

            var inputRows = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in (System.Collections.IEnumerable)InputGrid.ItemsSource)
            {
                var tx = row?.GetType().GetProperty("TxID")?.GetValue(row)?.ToString();
                if (!string.IsNullOrWhiteSpace(tx) && !inputRows.ContainsKey(tx))
                    inputRows[tx] = row!;
            }

            var resultRows = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in (System.Collections.IEnumerable)ResultGrid.ItemsSource)
            {
                var tx = row?.GetType().GetProperty("TxID")?.GetValue(row)?.ToString();
                if (!string.IsNullOrWhiteSpace(tx) && !resultRows.ContainsKey(tx))
                    resultRows[tx] = row!;
            }

            foreach (var txid in inputRows.Keys.Intersect(resultRows.Keys, StringComparer.OrdinalIgnoreCase))
            {
                var inRow = inputRows[txid];
                var outRow = resultRows[txid];

                MarkLocus(txid, inRow, outRow, "A1", "A2");
                MarkLocus(txid, inRow, outRow, "B1", "B2");
                MarkLocus(txid, inRow, outRow, "C1", "C2");
                MarkLocus(txid, inRow, outRow, "DRB11", "DRB12");
                MarkLocus(txid, inRow, outRow, "DRB3451", "DRB3452");
                MarkLocus(txid, inRow, outRow, "DQB11", "DQB12");
                MarkLocus(txid, inRow, outRow, "DQA11", "DQA12");
                MarkLocus(txid, inRow, outRow, "DPB11", "DPB12");
                MarkLocus(txid, inRow, outRow, "DPA11", "DPA12");
            }

            InputGrid.Items.Refresh();
            ResultGrid.Items.Refresh();
        }

        // ===========================================================
        // SHARED EXCEL MISMATCH HIGHLIGHTING
        // ===========================================================
        //
        // Uses the SAME comparison logic as MarkLocus.
        //
        // Every imputed allele is compared against the cleaned
        // input at the corresponding locus.
        //
        // Missing input alleles are treated as unmatched.
        // Therefore, imputed alleles at untyped loci appear red.

        private void HighlightExcelMismatches(
            IXLWorksheet worksheet,
            IReadOnlyList<ImputedDisplay> results,
            Dictionary<string, InputRecord> transformedByTx)
        {
            var loci = new (string Locus, string P1, string P2)[]
            {
        ("A", "A1", "A2"),
        ("B", "B1", "B2"),
        ("C", "C1", "C2"),
        ("DRB1", "DRB11", "DRB12"),
        ("DRB345", "DRB3451", "DRB3452"),
        ("DQB1", "DQB11", "DQB12"),
        ("DQA1", "DQA11", "DQA12"),
        ("DPB1", "DPB11", "DPB12"),
        ("DPA1", "DPA11", "DPA12")
            };

            var columnMap = new Dictionary<string, int>(
                StringComparer.OrdinalIgnoreCase);

            var lastColumn = worksheet.LastColumnUsed();

            if (lastColumn == null)
                return;

            // Identify worksheet columns by their headers.
            for (int col = 1;
                 col <= lastColumn.ColumnNumber();
                 col++)
            {
                string header = worksheet.Cell(1, col).GetString();

                if (!string.IsNullOrWhiteSpace(header))
                    columnMap[header] = col;
            }

            for (int index = 0; index < results.Count; index++)
            {
                ImputedDisplay output = results[index];

                if (!transformedByTx.TryGetValue(
                        output.TxID,
                        out InputRecord? input))
                {
                    continue;
                }

                int excelRow = index + 2;

                foreach (var locus in loci)
                {
                    string[] inputAlleles =
                        input.Loci.TryGetValue(
                            locus.Locus,
                            out string[]? alleles)
                            ? alleles
                            : Array.Empty<string>();

                    string input1 =
                        inputAlleles.Length > 0
                            ? NormalizeForHighlight(inputAlleles[0])
                            : "";

                    string input2 =
                        inputAlleles.Length > 1
                            ? NormalizeForHighlight(inputAlleles[1])
                            : "";

                    string output1 =
                        NormalizeForHighlight(
                            GetProp(output, locus.P1));

                    string output2 =
                        NormalizeForHighlight(
                            GetProp(output, locus.P2));

                    // Exact same duplicate-aware matching strategy
                    // used by the existing MarkLocus method.
                    var inputPool = new List<string>(
                        new[] { input1, input2 }
                            .Where(x => !string.IsNullOrWhiteSpace(x)));

                    bool mismatch1 =
                        !TryConsume(inputPool, output1);

                    bool mismatch2 =
                        !TryConsume(inputPool, output2);

                    if (mismatch1 &&
                        columnMap.TryGetValue(
                            locus.P1,
                            out int column1))
                    {
                        var cell = worksheet.Cell(excelRow, column1);

                        cell.Style.Font.FontColor = XLColor.Red;
                        cell.Style.Font.Bold = true;
                    }

                    if (mismatch2 &&
                        columnMap.TryGetValue(
                            locus.P2,
                            out int column2))
                    {
                        var cell = worksheet.Cell(excelRow, column2);

                        cell.Style.Font.FontColor = XLColor.Red;
                        cell.Style.Font.Bold = true;
                    }
                }
            }
        }

        private void MarkLocus(string txid, object inRow, object outRow, string p1, string p2)
        {
            string in1 = NormalizeForHighlight(GetProp(inRow, p1));
            string in2 = NormalizeForHighlight(GetProp(inRow, p2));
            string out1 = NormalizeForHighlight(GetProp(outRow, p1));
            string out2 = NormalizeForHighlight(GetProp(outRow, p2));

            var outPool = new List<string>(new[] { out1, out2 }.Where(s => !string.IsNullOrWhiteSpace(s)));
            bool in1Mismatch = !TryConsume(outPool, in1);
            bool in2Mismatch = !TryConsume(outPool, in2);

            var inPool = new List<string>(new[] { in1, in2 }.Where(s => !string.IsNullOrWhiteSpace(s)));
            bool out1Mismatch = !TryConsume(inPool, out1);
            bool out2Mismatch = !TryConsume(inPool, out2);

            _inputMismatchMap[$"{txid}|{p1}"] = (!string.IsNullOrWhiteSpace(in1)) && in1Mismatch;
            _inputMismatchMap[$"{txid}|{p2}"] = (!string.IsNullOrWhiteSpace(in2)) && in2Mismatch;

            _resultMismatchMap[$"{txid}|{p1}"] = (!string.IsNullOrWhiteSpace(out1)) && out1Mismatch;
            _resultMismatchMap[$"{txid}|{p2}"] = (!string.IsNullOrWhiteSpace(out2)) && out2Mismatch;
        }

        private bool TryConsume(List<string> pool, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return true;

            int idx = pool.FindIndex(x => x.Equals(value, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                pool.RemoveAt(idx);
                return true;
            }

            return false;
        }

        private string GetProp(object obj, string propName)
            => obj.GetType().GetProperty(propName)?.GetValue(obj)?.ToString() ?? "";




        private string NormalizeForHighlight(string allele)
        {
            if (string.IsNullOrWhiteSpace(allele))
                return "";

            allele = allele.Trim();

            // ✅ Only clean suffixes in 2-field mode
            if (rbTwoField.IsChecked == true)
            {
                if (allele.EndsWith("G", StringComparison.OrdinalIgnoreCase) ||
                    allele.EndsWith("P", StringComparison.OrdinalIgnoreCase))
                {
                    allele = allele.Substring(0, allele.Length - 1);
                }

                return AlleleUtils.ToTwoField(allele);
            }

            // ✅ 1-field mode (already clean)
            if (rbOneField.IsChecked == true)
            {
                return AlleleUtils.ToOneField(allele);
            }

            // ✅ User provided mode → leave raw
            return allele;
        }




        // ===========================================================
        // DOUBLE CLICK SYNC
        // ===========================================================
        private void InputGrid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (InputGrid.CurrentItem == null) return;

            int index = InputGrid.Items.IndexOf(InputGrid.CurrentItem);
            if (index < 0 || index >= ResultGrid.Items.Count) return;

            ResultGrid.SelectedItem = ResultGrid.Items[index];
            ResultGrid.ScrollIntoView(ResultGrid.SelectedItem);
        }

        private void ResultGrid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (ResultGrid.CurrentItem == null) return;

            int index = ResultGrid.Items.IndexOf(ResultGrid.CurrentItem);
            if (index < 0 || index >= InputGrid.Items.Count) return;

            InputGrid.SelectedItem = InputGrid.Items[index];
            InputGrid.ScrollIntoView(InputGrid.SelectedItem);
        }

        // ===========================================================
        // REMOVE INAPPLICABLE EXCEL RESULT COLUMNS
        // ===========================================================

        private static void RemoveExcelColumns(
            IXLWorksheet worksheet,
            params string[] columnNames)
        {
            var lastColumn = worksheet.LastColumnUsed();

            if (lastColumn == null)
                return;

            var namesToRemove = new HashSet<string>(
                columnNames,
                StringComparer.OrdinalIgnoreCase);

            // Delete from right to left so column positions
            // do not shift before the next deletion.
            for (int col = lastColumn.ColumnNumber();
                 col >= 1;
                 col--)
            {
                string header =
                    worksheet.Cell(1, col).GetString();

                if (namesToRemove.Contains(header))
                {
                    worksheet.Column(col).Delete();
                }
            }
        }


        // ===========================================================
        // EXCEL PERCENTAGE FORMATTING
        // Values are already multiplied by 100.
        // ===========================================================

        private static void FormatPercentageColumns(
            IXLWorksheet worksheet)
        {
            var lastColumn = worksheet.LastColumnUsed();
            var lastRow = worksheet.LastRowUsed();

            if (lastColumn == null || lastRow == null)
                return;

            int lastColumnNumber = lastColumn.ColumnNumber();
            int lastRowNumber = lastRow.RowNumber();

            if (lastRowNumber < 2)
                return;

            for (int col = 1; col <= lastColumnNumber; col++)
            {
                string header = worksheet.Cell(1, col).GetString();

                bool isPercentage =
                    header.Equals(
                        "PercentOfTop15",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "TopDiplotypePercentOfTop15",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "ShareOfTop15PhasedPercent",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "ShareOfTop15UnphasedPercent",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "PhaseShareOfGenotypePercent",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "LeadingPhaseSharePercent",
                        StringComparison.OrdinalIgnoreCase);

                if (!isPercentage)
                    continue;

                worksheet
                    .Range(2, col, lastRowNumber, col)
                    .Style.NumberFormat.Format =
                    "0.00";
            }
        }


        // ===========================================================
        // EXCEL FREQUENCY FORMATTING
        // Scientific notation with four significant figures.
        // ===========================================================

        private static void FormatFrequencyColumns(
            IXLWorksheet worksheet)
        {
            var lastColumn = worksheet.LastColumnUsed();
            var lastRow = worksheet.LastRowUsed();

            if (lastColumn == null || lastRow == null)
                return;

            int lastColumnNumber = lastColumn.ColumnNumber();
            int lastRowNumber = lastRow.RowNumber();

            if (lastRowNumber < 2)
                return;

            for (int col = 1; col <= lastColumnNumber; col++)
            {
                string header = worksheet.Cell(1, col).GetString();

                bool isFrequency =
                    header.Equals(
                        "FreqH1",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "FreqH2",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "FreqDip",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "Top15FrequencySum",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "UnphasedGenotypeFrequency",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "Haplotype1Frequency",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "Haplotype2Frequency",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "DiplotypeFrequency",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "RepresentativeDiplotypeFrequency",
                        StringComparison.OrdinalIgnoreCase);

                if (!isFrequency)
                    continue;

                worksheet
                    .Range(2, col, lastRowNumber, col)
                    .Style.NumberFormat.Format =
                    "0.000E+00";
            }
        }


        // ===========================================================
        // EXPORT (simple, compiling export so your squiggles go away)
        // ===========================================================
        private void Export_Click(object sender, RoutedEventArgs e)
        {
            if (_rawInputData == null || _rawInputData.Count == 0)
            {
                MessageBox.Show("No input loaded to export.");
                return;
            }

            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = $"Imputation_Export_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
            };

            if (dlg.ShowDialog() != true) return;

            try
            {

                using var wb = new XLWorkbook();

                // ===========================================================
                // FINAL RESULTS FOR EXCEL EXPORT
                // ===========================================================

                // Ensure one phased result per sample.
                var phasedResults = _allResults
                    .GroupBy(
                        x => x.TxID,
                        StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.Last())
                    .ToList();

                // Ensure one unphased result per sample.
                var unphasedResults = _unphasedImputedResults
                    .GroupBy(
                        x => x.TxID,
                        StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.Last())
                    .ToList();

                // Lookup for fully harmonized input.
                var transformedByTx = _lastTransformedInputs
                    .GroupBy(
                        x => x.TxID,
                        StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g => g.First(),
                        StringComparer.OrdinalIgnoreCase);

                // ===========================================================
                // Sheet 1: Raw Input (FULL alleles)
                // ===========================================================
                var wsRaw = wb.Worksheets.Add("Raw Input");

                var rawTable = _rawInputData.Select(r => new
                {
                    r.TxID,
                    r.Ethnicity,
                    r.PatType,
                    A1 = r.Loci.ContainsKey("A") ? r.Loci["A"][0] : "",
                    A2 = r.Loci.ContainsKey("A") ? r.Loci["A"][1] : "",
                    B1 = r.Loci.ContainsKey("B") ? r.Loci["B"][0] : "",
                    B2 = r.Loci.ContainsKey("B") ? r.Loci["B"][1] : "",
                    C1 = r.Loci.ContainsKey("C") ? r.Loci["C"][0] : "",
                    C2 = r.Loci.ContainsKey("C") ? r.Loci["C"][1] : "",
                    DRB11 = r.Loci.ContainsKey("DRB1") ? r.Loci["DRB1"][0] : "",
                    DRB12 = r.Loci.ContainsKey("DRB1") ? r.Loci["DRB1"][1] : "",
                    DRB3451 = r.Loci.ContainsKey("DRB345") ? r.Loci["DRB345"][0] : "",
                    DRB3452 = r.Loci.ContainsKey("DRB345") ? r.Loci["DRB345"][1] : "",
                    DQB11 = r.Loci.ContainsKey("DQB1") ? r.Loci["DQB1"][0] : "",
                    DQB12 = r.Loci.ContainsKey("DQB1") ? r.Loci["DQB1"][1] : "",
                    DQA11 = r.Loci.ContainsKey("DQA1") ? r.Loci["DQA1"][0] : "",
                    DQA12 = r.Loci.ContainsKey("DQA1") ? r.Loci["DQA1"][1] : "",
                    DPB11 = r.Loci.ContainsKey("DPB1") ? r.Loci["DPB1"][0] : "",
                    DPB12 = r.Loci.ContainsKey("DPB1") ? r.Loci["DPB1"][1] : "",
                    DPA11 = r.Loci.ContainsKey("DPA1") ? r.Loci["DPA1"][0] : "",
                    DPA12 = r.Loci.ContainsKey("DPA1") ? r.Loci["DPA1"][1] : ""
                }).ToList();

                wsRaw.Cell(1, 1).InsertTable(rawTable);
                wsRaw.Columns().AdjustToContents();

                // ===========================================================
                // Sheet 2: Transformed Input (as displayed)
                // ===========================================================
                var wsInput = wb.Worksheets.Add("Transformed Input");
                var inputItems = InputGrid.ItemsSource as System.Collections.IEnumerable;

                if (inputItems != null)
                {
                    var inputList = inputItems.Cast<object>().ToList();
                    wsInput.Cell(1, 1).InsertTable(inputList);
                    wsInput.Columns().AdjustToContents();
                }


                var wsMismatch =
                    wb.Worksheets.Add("Mismatch Review - Phased");

                if (phasedResults.Count > 0)
                {
                    wsMismatch
                        .Cell(1, 1)
                        .InsertTable(phasedResults);

                    HighlightExcelMismatches(
                        wsMismatch,
                        phasedResults,
                        transformedByTx);
                }
                else
                {
                    wsMismatch.Cell(1, 1).Value =
                        "No phased imputation results were available.";
                }

                wsMismatch.Columns().AdjustToContents();


                // ===========================================================
                // Sheet 5: QC Report
                // ===========================================================
                var wsQc = wb.Worksheets.Add("QC Report");

                string qcText = _standardizedQcReport ?? "";

                string[] lines = qcText.Split(
                    new[] { "\r\n", "\n" },
                    StringSplitOptions.None);

                // Column headers

                wsQc.Cell(1, 1).Value = "QC Metric";
                wsQc.Cell(1, 2).Value = "Phased";
                wsQc.Cell(1, 3).Value = "Unphased";

                wsQc.Range(1, 1, 1, 3).Style.Font.Bold = true;

                // Write QC report lines

                for (int i = 0; i < lines.Length; i++)
                {
                    string[] fields = lines[i].Split('\t');

                    int row = i + 2;

                    wsQc.Cell(row, 1).Value =
                        fields.Length > 0 ? fields[0] : "";

                    if (fields.Length > 1)
                    {
                        wsQc.Cell(row, 2).Value = fields[1];
                    }

                    if (fields.Length > 2)
                    {
                        wsQc.Cell(row, 3).Value = fields[2];
                    }
                }

                // Column widths

                wsQc.Column(1).Width = 58;
                wsQc.Column(2).Width = 26;
                wsQc.Column(3).Width = 26;

                // Font

                wsQc.Columns(1, 3).Style.Font.FontName = "Consolas";
                wsQc.Columns(1, 3).Style.Font.FontSize = 11;

                // Freeze header row

                wsQc.SheetView.FreezeRows(1);

                // Improve QC worksheet formatting.

                int lastQcRow = wsQc.LastRowUsed().RowNumber();

                for (int row = 2; row <= lastQcRow; row++)
                {
                    string label = wsQc.Cell(row, 1)
                        .GetString()
                        .Trim();

                    // Hide decorative separator rows.

                    if (label.Length > 0 &&
                        label.All(c => c == '='))
                    {
                        wsQc.Row(row).Hide();
                        continue;
                    }

                    // Format major QC section headings.

                    bool isMajorHeading =
                        label.StartsWith("ONE-FIELD CONCORDANCE") ||
                        label.StartsWith("G-GROUP CONCORDANCE") ||
                        label.StartsWith("STRICT TWO-FIELD CONCORDANCE") ||
                        label.Equals("SEROLOGICAL CONCORDANCE");

                    if (isMajorHeading)
                    {
                        var headingRange = wsQc.Range(
                            row, 1, row, 3);

                        headingRange.Style.Font.Bold = true;

                        headingRange.Style.Fill.BackgroundColor =
                            ClosedXML.Excel.XLColor.FromHtml("#D9EAF7");

                        headingRange.Style.Font.FontSize = 12;
                    }

                    // Format allele-level and sample-level headings.

                    bool isSubheading =
                        label.StartsWith("ALLELE LEVEL") ||
                        label.StartsWith("SAMPLE LEVEL");

                    if (isSubheading)
                    {
                        var subheadingRange = wsQc.Range(
                            row, 1, row, 3);

                        subheadingRange.Style.Font.Bold = true;

                        subheadingRange.Style.Fill.BackgroundColor =
                            ClosedXML.Excel.XLColor.FromHtml("#EAF2F8");
                    }

                    // Format repeated column headers.

                    bool isColumnHeader =
                        label.Equals("Locus") ||
                        label.Equals("Locus Combination");

                    if (isColumnHeader)
                    {
                        var headerRange = wsQc.Range(
                            row, 1, row, 3);

                        headerRange.Style.Font.Bold = true;

                        headerRange.Style.Fill.BackgroundColor =
                            ClosedXML.Excel.XLColor.FromHtml("#DCEAF7");

                        headerRange.Style.Border.BottomBorder =
                            ClosedXML.Excel.XLBorderStyleValues.Thin;
                    }
                }

                // Wrap the long QC reference note, matching the fixed workbook.
                for (int qcRow = 2; qcRow <= lastQcRow; qcRow++)
                {
                    string qcLabel = wsQc.Cell(qcRow, 1).GetString().Trim();
                    if (qcLabel.StartsWith(
                        "DQA1 serological concordance is limited by",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        wsQc.Cell(qcRow, 1).Style.Alignment.WrapText = true;
                        wsQc.Row(qcRow).Height = 45;
                    }
                }
                // Keep the existing three-column layout.

                wsQc.Column(1).Width = 58;
                wsQc.Column(2).Width = 26;
                wsQc.Column(3).Width = 26;

                // Format repeated concordance table headers.

                for (int row = 2; row <= wsQc.LastRowUsed().RowNumber(); row++)
                {
                    string label = wsQc.Cell(row, 1)
                        .GetString()
                        .Trim();

                    bool isTableHeader =
                        label.Equals(
                            "Locus",
                            StringComparison.OrdinalIgnoreCase) ||
                        label.Equals(
                            "Locus Combination",
                            StringComparison.OrdinalIgnoreCase);

                    if (isTableHeader)
                    {
                        var headerRange = wsQc.Range(
                            row,
                            1,
                            row,
                            3);

                        headerRange.Style.Font.Bold = true;

                        headerRange.Style.Fill.BackgroundColor =
                            ClosedXML.Excel.XLColor.FromHtml("#DCEAF7");

                        headerRange.Style.Border.BottomBorder =
                            ClosedXML.Excel.XLBorderStyleValues.Thin;
                    }
                }


                // ===========================================================
                // Sheet 6: Run Settings (NEW)
                // ===========================================================
                var wsSettings = wb.Worksheets.Add("Run Settings");
                wsSettings.Cell(1, 1).Value = "Setting";
                wsSettings.Cell(1, 2).Value = "Value";
                wsSettings.Row(1).Style.Font.Bold = true;

                // If no run has occurred yet, build a live snapshot
                var settings = (_lastRunSettings != null && _lastRunSettings.Count > 0)
                    ? _lastRunSettings
                    : BuildRunSettingsSnapshot(GetUseLocusMap(),
                                               (cbUseIterativeApproach?.IsChecked == true),
                                               (cbConvertToGGroup?.IsChecked == true),
                                               GetResolutionMode(),
                                               (_imputationWorklist ?? _inputData ?? new List<InputRecord>()).Count);

                int r = 2;

                var hiddenSettings = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase)
                {
                        "tbTopHaps_TextBoxValue",
                        "Drb345ReferenceCorrections"
                };

                foreach (var kv in settings)
                {
                    if (hiddenSettings.Contains(kv.Key))
                        continue;

                    wsSettings.Cell(r, 1).Value = kv.Key;
                    wsSettings.Cell(r, 2).Value = kv.Value;
                    r++;
                }

                wsSettings.Columns().AdjustToContents();

                //// ===========================================================
                //// Sheet 7: Cleaning Audit (per-sample cleaning actions)
                //// ===========================================================
                //var wsAudit = wb.Worksheets.Add("DRB345 Cleaning Audit");
                //wsAudit.Cell(1, 1).Value = "TxID";
                //wsAudit.Cell(1, 2).Value = "Cleaning Actions Applied";
                //wsAudit.Row(1).Style.Font.Bold = true;

                //var auditMap = BuildCleaningAudit();
                //int ar = 2;
                //foreach (var res in _allResults)
                //{
                //    var notes = auditMap.TryGetValue(res.TxID, out var list) && list.Count > 0
                //        ? list
                //        : new List<string>();

                //    wsAudit.Cell(ar, 1).Value = res.TxID;
                //    wsAudit.Cell(ar, 2).Value =
                //        notes.Count > 0 ? string.Join("\n", notes) : "(no cleaning actions)";
                //    wsAudit.Cell(ar, 2).Style.Alignment.WrapText = true;
                //    ar++;
                //}
                //wsAudit.Cell(ar + 1, 1).Value =
                //    $"Samples with ≥1 cleaning action: {_allResults.Count(x => !string.IsNullOrWhiteSpace(x.CleaningSummary))}";
                //wsAudit.Column(1).AdjustToContents();
                //wsAudit.Column(2).Width = 90;


                // ===========================================================
                // Sheet 8: Top 15 Diplotypes
                // ===========================================================

                var wsTop =
                    wb.Worksheets.Add(
                        "Top 15 - Phased");


                if (_topDiplotypeRows.Count > 0)
                {
                    wsTop
                        .Cell(1, 1)
                        .InsertTable(
                            _topDiplotypeRows);
                }
                else
                {
                    wsTop.Cell(1, 1).Value =
                        "No successful imputation results were available.";
                }


                wsTop.Columns().AdjustToContents();

                // ===========================================================
                // Sheet 9: Top 15 Unphased Genotypes
                // ===========================================================
                var wsTopUnphased =
                    wb.Worksheets.Add(
                        "Top 15 Unphased");

                if (_topUnphasedGenotypeRows.Count > 0)
                {
                    wsTopUnphased
                        .Cell(1, 1)
                        .InsertTable(
                            _topUnphasedGenotypeRows);
                }
                else
                {
                    wsTopUnphased.Cell(1, 1).Value =
                        "No unphased genotype results were available.";
                }

                wsTopUnphased.Columns().AdjustToContents();

                // ===========================================================
                // MISMATCH REVIEW - UNPHASED
                // ===========================================================
                //
                // This worksheet contains the independently selected
                // rank-1 complete nine-locus unphased genotype.
                //
                // It uses the same mismatch comparison as the phased
                // worksheet.
                //
                // Alleles absent from the cleaned input are highlighted
                // red, including imputed alleles at completely untyped
                // loci.

                var wsUnphasedMismatch =
                    wb.Worksheets.Add("Mismatch Review - Unphased");

                if (unphasedResults.Count > 0)
                {
                    wsUnphasedMismatch
                        .Cell(1, 1)
                        .InsertTable(unphasedResults);

                    HighlightExcelMismatches(
                        wsUnphasedMismatch,
                        unphasedResults,
                        transformedByTx);
                }
                else
                {
                    wsUnphasedMismatch.Cell(1, 1).Value =
                        "No unphased imputation results were available.";
                }

                wsUnphasedMismatch.Columns().AdjustToContents();

                // ===========================================================
                // MANUSCRIPT RELEASE: REMOVE UNWANTED RESULT COLUMNS
                // ===========================================================

                // Phased mismatch review
                RemoveExcelColumns(
                    wsMismatch,
                    "ShareOfTop15UnphasedPercent",
                    "LeadingPhaseSharePercent",
                    "TopDiplotypePercentOfTop15",
                    "PhaseShareOfGenotypePercent",
                    "UnphasedGenotypeFrequency",
                    "UnphasedCompatibleDiplotypeCount",
                    "AntigenCorrectAllPossible",
                    "AntigenTotalAllPossible",
                    "AntigenAccuracyAllPossible",
                    "AntigenCorrectInputObserved",
                    "AntigenTotalInputObserved",
                    "AntigenAccuracyInputObserved"
                );

                // Unphased mismatch review
                RemoveExcelColumns(
                    wsUnphasedMismatch,
                    "ShareOfTop15PhasedPercent",
                    "PhaseShareOfGenotypePercent",
                    "TopDiplotypePercentOfTop15",
                    "Top15FrequencySum",
                    "LeadingPhaseSharePercent",
                    "UnphasedCompatibleDiplotypeCount",
                    "AntigenCorrectAllPossible",
                    "AntigenTotalAllPossible",
                    "AntigenAccuracyAllPossible",
                    "AntigenCorrectInputObserved",
                    "AntigenTotalInputObserved",
                    "AntigenAccuracyInputObserved"
                );

                // Top 15 phased diplotypes
                RemoveExcelColumns(
                    wsTop,
                    "PhaseShareOfGenotypePercent"
                );

                // Top 15 unphased genotypes
                RemoveExcelColumns(
                    wsTopUnphased,
                    "LeadingPhaseSharePercent"
                );

                // ===========================================================
                // MANUSCRIPT RELEASE: RENAME PERCENTAGE COLUMN HEADERS
                // ===========================================================

                // Phased mismatch review
                foreach (var cell in wsMismatch.Row(1).CellsUsed())
                {
                    if (cell.GetString() == "ShareOfTop15PhasedPercent")
                    {
                        cell.Value = "PercentOfTop15";
                    }
                }

                // Unphased mismatch review
                foreach (var cell in wsUnphasedMismatch.Row(1).CellsUsed())
                {
                    if (cell.GetString() == "ShareOfTop15UnphasedPercent")
                    {
                        cell.Value = "PercentOfTop15";
                    }
                }



                // ===========================================================
                // FINAL WORKSHEET ORDER
                // ===========================================================

                wb.Worksheet("Run Settings").Position = 1;

                wb.Worksheet("QC Report").Position = 2;

                wb.Worksheet("Raw Input").Position = 3;

                wb.Worksheet("Transformed Input").Position = 4;

                wb.Worksheet("Mismatch Review - Phased").Position = 5;

                wb.Worksheet("Mismatch Review - Unphased").Position = 6;

                wb.Worksheet("Top 15 - Phased").Position = 7;

                wb.Worksheet("Top 15 Unphased").Position = 8;

                //wb.Worksheet("DRB345 Cleaning Audit").Position = 9;

                // ===========================================================
                // APPLY CONSISTENT EXCEL NUMERIC FORMATTING
                // ===========================================================

                foreach (var worksheet in wb.Worksheets)
                {
                    FormatFrequencyColumns(worksheet);
                    FormatPercentageColumns(worksheet);
                }

                // ===========================================================
                // SAVE
                // ===========================================================
                wb.SaveAs(dlg.FileName);

                MessageBox.Show(
                    "Export complete.",
                    "HLA Imputation Tool",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);

            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Excel export failed.\n\n" +
                    "Error type:\n" +
                    ex.GetType().FullName +
                    "\n\nError message:\n" +
                    ex.Message +
                    "\n\nDetailed error:\n" +
                    ex.ToString(),
                    "Excel Export Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
    }
}
