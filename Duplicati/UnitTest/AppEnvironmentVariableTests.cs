// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
// 
// Permission is hereby granted, free of charge, to any person obtaining a 
// copy of this software and associated documentation files (the "Software"), 
// to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, 
// and/or sell copies of the Software, and to permit persons to whom the 
// Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in 
// all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS 
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, 
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER 
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING 
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.

using System;
using System.Collections.Generic;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.UsageReporter;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests for the environment variables that have the application name in their name.
/// They were first read with the casing of the application name, such as
/// <c>AUTOUPDATER_Duplicati_URLS</c>, and are now also read in upper case.
/// </summary>
[TestFixture]
[Category("AutoUpdater")]
[NonParallelizable]
public class AppEnvironmentVariableTests
{
    /// <summary>
    /// A template for a name that no other test or program uses
    /// </summary>
    private string m_template = null!;

    /// <summary>
    /// The name with the casing of the application name
    /// </summary>
    private string m_mixedCaseName = null!;

    /// <summary>
    /// The name in upper case
    /// </summary>
    private string m_upperCaseName = null!;

    [SetUp]
    public void SetUp()
    {
        m_template = $"UNITTEST_{{0}}_{Guid.NewGuid():N}";
        m_mixedCaseName = string.Format(m_template, AutoUpdateSettings.AppName);
        m_upperCaseName = m_mixedCaseName.ToUpperInvariant();
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(m_mixedCaseName, null);
        Environment.SetEnvironmentVariable(m_upperCaseName, null);
    }

    [Test]
    public void TheNameInUpperCaseIsRead()
    {
        Environment.SetEnvironmentVariable(m_upperCaseName, "upper");

        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariable(m_template), Is.EqualTo("upper"));
    }

    [Test]
    public void TheNameWithTheCasingOfTheApplicationNameIsStillRead()
    {
        Assert.That(m_mixedCaseName, Is.Not.EqualTo(m_upperCaseName), "The test needs a name that is not in upper case");
        Environment.SetEnvironmentVariable(m_mixedCaseName, "mixed");

        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariable(m_template), Is.EqualTo("mixed"));
    }

    [Test]
    public void TheNameInUpperCaseIsUsedWhenBothAreSet()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("The names of environment variables are not case sensitive on Windows, so there is only one variable");

        Environment.SetEnvironmentVariable(m_mixedCaseName, "mixed");
        Environment.SetEnvironmentVariable(m_upperCaseName, "upper");

        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariable(m_template), Is.EqualTo("upper"));
    }

    [Test]
    public void AnEmptyValueInUpperCaseDoesNotHideTheOtherName()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("The names of environment variables are not case sensitive on Windows, so there is only one variable");

        Environment.SetEnvironmentVariable(m_mixedCaseName, "mixed");
        Environment.SetEnvironmentVariable(m_upperCaseName, " ");

        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariable(m_template), Is.EqualTo("mixed"));
    }

    [Test]
    public void NothingIsReadWhenNeitherNameIsSet()
    {
        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariable(m_template), Is.Null);
    }

    [Test]
    public void APreloadValueInUpperCaseDoesNotReplaceTheOtherName()
    {
        // The preload settings do not overwrite a variable that is set, and the name in upper case is read first
        Environment.SetEnvironmentVariable(m_mixedCaseName, "environment");

        PreloadSettingsLoader.ApplyEnvironmentVariables(new Dictionary<string, string> { [m_upperCaseName] = "preload" });

        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariable(m_template), Is.EqualTo("environment"));
    }

    [Test]
    public void APreloadValueWithTheCasingOfTheApplicationNameDoesNotReplaceTheOtherName()
    {
        Environment.SetEnvironmentVariable(m_upperCaseName, "environment");

        PreloadSettingsLoader.ApplyEnvironmentVariables(new Dictionary<string, string> { [m_mixedCaseName] = "preload" });

        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariable(m_template), Is.EqualTo("environment"));
        Assert.That(Environment.GetEnvironmentVariable(m_mixedCaseName), Is.Not.EqualTo("preload"));
    }

    [Test]
    public void APreloadValueIsAppliedWhenNeitherNameIsSet()
    {
        PreloadSettingsLoader.ApplyEnvironmentVariables(new Dictionary<string, string> { [m_upperCaseName] = "preload" });

        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariable(m_template), Is.EqualTo("preload"));
    }

    [Test]
    public void TheNamesShownToTheUserAreInUpperCase()
    {
        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariableName(UpdaterManager.SKIPUPDATE_ENVNAME_TEMPLATE), Is.EqualTo("AUTOUPDATER_DUPLICATI_SKIP_UPDATE"));
        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariableName(AutoUpdateSettings.UPDATEURL_ENVNAME_TEMPLATE), Is.EqualTo("AUTOUPDATER_DUPLICATI_URLS"));
        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariableName(AutoUpdateSettings.UPDATECHANNEL_ENVNAME_TEMPLATE), Is.EqualTo("AUTOUPDATER_DUPLICATI_CHANNEL"));
        Assert.That(AutoUpdateSettings.GetAppEnvironmentVariableName(Reporter.DISABLED_ENVNAME_TEMPLATE), Is.EqualTo("USAGEREPORTER_DUPLICATI_LEVEL"));
    }
}
