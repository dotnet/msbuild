// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Build.BuildCheck.Infrastructure;
using Microsoft.Build.Collections;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Experimental.BuildCheck.Infrastructure;
using Microsoft.Build.Shared;

namespace Microsoft.Build.Experimental.BuildCheck.Checks;

internal class PropertiesUsageCheck : WorkerNodeCheck
{
    private static readonly CheckRule _usedBeforeInitializedRule = new CheckRule("BC0201", "PropertyUsedBeforeDeclared",
        ResourceUtilities.GetResourceString("BuildCheck_BC0201_Title")!,
        ResourceUtilities.GetResourceString("BuildCheck_BC0201_MessageFmt")!,
        new CheckConfiguration() { RuleId = "BC0201", Severity = CheckResultSeverity.Warning, EvaluationCheckScope = EvaluationCheckScope.ProjectFileOnly });

    private static readonly CheckRule _initializedAfterUsedRule = new CheckRule("BC0202", "PropertyDeclaredAfterUsed",
        ResourceUtilities.GetResourceString("BuildCheck_BC0202_Title")!,
        ResourceUtilities.GetResourceString("BuildCheck_BC0202_MessageFmt")!,
        new CheckConfiguration() { RuleId = "BC0202", Severity = CheckResultSeverity.Warning, EvaluationCheckScope = EvaluationCheckScope.ProjectFileOnly });

    private static readonly CheckRule _unusedPropertyRule = new CheckRule("BC0203", "UnusedPropertyDeclared",
        ResourceUtilities.GetResourceString("BuildCheck_BC0203_Title")!,
        ResourceUtilities.GetResourceString("BuildCheck_BC0203_MessageFmt")!,
        new CheckConfiguration() { RuleId = "BC0203", Severity = CheckResultSeverity.None, EvaluationCheckScope = EvaluationCheckScope.ProjectFileOnly });

    internal static readonly IReadOnlyList<CheckRule> SupportedRulesList = [_usedBeforeInitializedRule, _initializedAfterUsedRule, _unusedPropertyRule];

    public override string FriendlyName => "MSBuild.PropertiesUsageAnalyzer";

    public override IReadOnlyList<CheckRule> SupportedRules => SupportedRulesList;

    private const int UninitializedReadRuleIndex = 0;   // BC0201
    private const int InitializedAfterUseRuleIndex = 1; // BC0202
    private const int UnusedPropertyRuleIndex = 2;      // BC0203

    private const string _allowUninitPropsInConditionsKey = "AllowUninitializedPropertiesInConditions";
    private bool _allowUninitPropsInConditions = false;

    public override void Initialize(ConfigurationContext configurationContext)
    {
        bool? allowUninitPropsInConditionsRule1 = null;
        bool? allowUninitPropsInConditionsRule2 = null;

        foreach (CustomConfigurationData customConfigurationData in configurationContext.CustomConfigurationData)
        {
            allowUninitPropsInConditionsRule1 =
                GetAllowUninitPropsInConditionsConfig(customConfigurationData, _usedBeforeInitializedRule.Id);
            allowUninitPropsInConditionsRule2 =
                GetAllowUninitPropsInConditionsConfig(customConfigurationData, _initializedAfterUsedRule.Id);
        }

        if (allowUninitPropsInConditionsRule1.HasValue &&
            allowUninitPropsInConditionsRule2.HasValue &&
            allowUninitPropsInConditionsRule1 != allowUninitPropsInConditionsRule2)
        {
            throw new BuildCheckConfigurationException(
                $"[{_usedBeforeInitializedRule.Id}] and [{_initializedAfterUsedRule.Id}] are not allowed to have differing configuration value for [{_allowUninitPropsInConditionsKey}]");
        }

        if (allowUninitPropsInConditionsRule1.HasValue || allowUninitPropsInConditionsRule2.HasValue)
        {
            _allowUninitPropsInConditions = allowUninitPropsInConditionsRule1 ?? allowUninitPropsInConditionsRule2 ?? false;
        }
    }

    private static bool? GetAllowUninitPropsInConditionsConfig(CustomConfigurationData customConfigurationData,
        string ruleId)
    {
        if (customConfigurationData.RuleId.Equals(ruleId, StringComparison.InvariantCultureIgnoreCase) &&
            (customConfigurationData.ConfigurationData?.TryGetValue(_allowUninitPropsInConditionsKey, out string? configVal) ?? false))
        {
            return bool.Parse(configVal);
        }

        return null;
    }

    public override void RegisterInternalActions(IInternalCheckRegistrationContext registrationContext)
    {
        // Subscribe to all three callbacks because per-project .editorconfig settings can enable
        // BC0201, BC0202, or BC0203 in a later project even when disabled in the project that materialized this check.
        registrationContext.RegisterPropertyReadAction(ProcessPropertyRead);
        registrationContext.RegisterPropertyWriteAction(ProcessPropertyWrite);
        registrationContext.RegisterProjectRequestProcessingDoneAction(DoneWithProject);
    }

    private static CheckConfigurationEffective GetRuleConfig(CheckConfigurationEffective[] configPerRule, int ruleIndex)
    {
        if (configPerRule.Length == 1)
        {
            return configPerRule[0];
        }

        Debug.Assert(
            configPerRule[ruleIndex].RuleId.Equals(SupportedRulesList[ruleIndex].Id, StringComparison.OrdinalIgnoreCase),
            $"Rule index {ruleIndex} does not match SupportedRulesList ordering.");
        return configPerRule[ruleIndex];
    }

    internal override bool IsBuiltIn => true;

    private Dictionary<string, IMSBuildElementLocation?> _writenProperties = new(MSBuildNameIgnoreCaseComparer.Default);
    private HashSet<string> _readProperties = new(MSBuildNameIgnoreCaseComparer.Default);
    // For the 'Property Initialized after used' check - we are interested in cases where:
    //   1. Property is read anywhere and then initialized in the checked scope.
    //   2. Property is read in the checked scope and then initialized anywhere.
    private Dictionary<string, IMSBuildElementLocation> _uninitializedReadsInScope = new(MSBuildNameIgnoreCaseComparer.Default);
    private Dictionary<string, IMSBuildElementLocation> _uninitializedReadsOutOfScope = new(MSBuildNameIgnoreCaseComparer.Default);
    private Dictionary<string, IMSBuildElementLocation> _uninitializedReadsInBC0201Scope = new(MSBuildNameIgnoreCaseComparer.Default);

    private void ProcessPropertyWrite(BuildCheckDataContext<PropertyWriteData> context)
    {
        PropertyWriteData writeData = context.Data;
        CheckConfigurationEffective unusedPropertyConfig = GetRuleConfig(context.ConfigPerRule, UnusedPropertyRuleIndex);
        CheckConfigurationEffective initializedAfterUseConfig = GetRuleConfig(context.ConfigPerRule, InitializedAfterUseRuleIndex);

        // If we want to track unused properties - store all definitions that are in scope.
        if (unusedPropertyConfig.IsEnabled && CheckScopeClassifier.IsActionInObservedScope(unusedPropertyConfig.EvaluationCheckScope,
                writeData.ElementLocation, writeData.ProjectFilePath))
        {
            _writenProperties[writeData.PropertyName] = writeData.ElementLocation;
        }

        if (!writeData.IsEmpty)
        {
            // Any non-empty definition disqualifies the property from BC0201 (never initialized).
            _uninitializedReadsInBC0201Scope.Remove(writeData.PropertyName);

            if (initializedAfterUseConfig.IsEnabled)
            {
                // Once a property is initialized, clear its pending reads so BC0202 reports only the first definition.

                if (_uninitializedReadsInScope.TryGetValue(writeData.PropertyName, out IMSBuildElementLocation? uninitInScopeReadLocation))
                {
                    _uninitializedReadsInScope.Remove(writeData.PropertyName);

                    context.ReportResult(BuildCheckResult.CreateBuiltIn(
                        _initializedAfterUsedRule,
                        uninitInScopeReadLocation,
                        writeData.PropertyName, writeData.ElementLocation?.LocationString ?? string.Empty));
                }

                if (_uninitializedReadsOutOfScope.TryGetValue(writeData.PropertyName, out IMSBuildElementLocation? uninitOutScopeReadLocation))
                {
                    _uninitializedReadsOutOfScope.Remove(writeData.PropertyName);

                    if (CheckScopeClassifier.IsActionInObservedScope(initializedAfterUseConfig.EvaluationCheckScope,
                            writeData.ElementLocation, writeData.ProjectFilePath))
                    {
                        context.ReportResult(BuildCheckResult.CreateBuiltIn(
                            _initializedAfterUsedRule,
                            uninitOutScopeReadLocation,
                            writeData.PropertyName, writeData.ElementLocation?.LocationString ?? string.Empty));
                    }
                }
            }
        }
    }

    private void ProcessPropertyRead(BuildCheckDataContext<PropertyReadData> context)
    {
        PropertyReadData readData = context.Data;
        CheckConfigurationEffective uninitializedReadConfig = GetRuleConfig(context.ConfigPerRule, UninitializedReadRuleIndex);
        CheckConfigurationEffective initializedAfterUseConfig = GetRuleConfig(context.ConfigPerRule, InitializedAfterUseRuleIndex);
        CheckConfigurationEffective unusedPropertyConfig = GetRuleConfig(context.ConfigPerRule, UnusedPropertyRuleIndex);

        // Self property initialization is not considered as a violation.
        if (readData.PropertyReadContext != PropertyReadContext.PropertyEvaluationSelf &&
            // If we are interested in missing usage checking - let's store, regardless of location of read.
            unusedPropertyConfig.IsEnabled)
        {
            _readProperties.Add(readData.PropertyName);
        }

        if (readData.IsUninitialized &&
            (uninitializedReadConfig.IsEnabled || initializedAfterUseConfig.IsEnabled) &&
            readData.PropertyReadContext != PropertyReadContext.PropertyEvaluationSelf &&
            readData.PropertyReadContext != PropertyReadContext.ConditionEvaluationWithOneSideEmpty &&
            (!_allowUninitPropsInConditions ||
             readData.PropertyReadContext != PropertyReadContext.ConditionEvaluation))
        {
            // We want to wait with reporting uninitialized reads until we are sure there wasn't later attempts to initialize them.
            if (initializedAfterUseConfig.IsEnabled)
            {
                if (CheckScopeClassifier.IsActionInObservedScope(initializedAfterUseConfig.EvaluationCheckScope,
                        readData.ElementLocation, readData.ProjectFilePath))
                {
                    _uninitializedReadsInScope[readData.PropertyName] = readData.ElementLocation;
                }
                // If uninitialized read happened in scope and out of scope - keep just that in scope.
                else if (!_uninitializedReadsInScope.ContainsKey(readData.PropertyName))
                {
                    _uninitializedReadsOutOfScope[readData.PropertyName] = readData.ElementLocation;
                }

                // Track BC0201 candidates under BC0201's own scope independently of BC0202's scope.
                if (uninitializedReadConfig.IsEnabled &&
                    CheckScopeClassifier.IsActionInObservedScope(uninitializedReadConfig.EvaluationCheckScope,
                        readData.ElementLocation, readData.ProjectFilePath))
                {
                    _uninitializedReadsInBC0201Scope[readData.PropertyName] = readData.ElementLocation;
                }
            }
            else if (CheckScopeClassifier.IsActionInObservedScope(uninitializedReadConfig.EvaluationCheckScope,
                         readData.ElementLocation, readData.ProjectFilePath))
            {
                // report immediately
                context.ReportResult(BuildCheckResult.CreateBuiltIn(
                    _usedBeforeInitializedRule,
                    readData.ElementLocation,
                    readData.PropertyName));
            }
        }
    }


    private void DoneWithProject(BuildCheckDataContext<ProjectRequestProcessingDoneData> context)
    {
        CheckConfigurationEffective unusedPropertyConfig = GetRuleConfig(context.ConfigPerRule, UnusedPropertyRuleIndex);
        CheckConfigurationEffective uninitializedReadConfig = GetRuleConfig(context.ConfigPerRule, UninitializedReadRuleIndex);

        if (unusedPropertyConfig.IsEnabled)
        {
            foreach (var propWithLocation in _writenProperties)
            {
                if (propWithLocation.Value != null && !_readProperties.Contains(propWithLocation.Key))
                {
                    context.ReportResult(BuildCheckResult.CreateBuiltIn(
                        _unusedPropertyRule,
                        propWithLocation.Value,
                        propWithLocation.Key));
                }
            }
        }

        // Report the remaining uninitialized reads - as if 'initialized after read' check was enabled - we cannot report
        //  uninitialized reads immediately (instead we wait if they are attempted to be initialized late).
        if (uninitializedReadConfig.IsEnabled)
        {
            foreach (var uninitializedRead in _uninitializedReadsInBC0201Scope)
            {
                context.ReportResult(BuildCheckResult.CreateBuiltIn(
                    _usedBeforeInitializedRule,
                    uninitializedRead.Value,
                    uninitializedRead.Key));
            }
        }

        _readProperties = new HashSet<string>(MSBuildNameIgnoreCaseComparer.Default);
        _writenProperties = new Dictionary<string, IMSBuildElementLocation?>(MSBuildNameIgnoreCaseComparer.Default);
        _uninitializedReadsInScope = new Dictionary<string, IMSBuildElementLocation>(MSBuildNameIgnoreCaseComparer.Default);
        _uninitializedReadsOutOfScope = new Dictionary<string, IMSBuildElementLocation>(MSBuildNameIgnoreCaseComparer.Default);
        _uninitializedReadsInBC0201Scope = new Dictionary<string, IMSBuildElementLocation>(MSBuildNameIgnoreCaseComparer.Default);
    }
}
