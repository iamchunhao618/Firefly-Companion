using Live2DCSharpSDK.Framework.Motion;
using Live2DCSharpSDK.WinUI.LApp;
using System;

namespace Firefly.Companion.Avatar;

/// <summary>
/// Thin bridge to the existing Cubism API. It deliberately suppresses a model
/// motion's embedded sound so GPT-SoVITS remains the only speech audio source.
/// </summary>
internal sealed class Live2dAvatarDriver(Func<LAppModel?> modelProvider) : IAvatarDriver
{
    public void SetExpression(string expressionId) => modelProvider()?.SetExpression(expressionId);

    public bool StartMotionSilently(string motionRef) =>
        modelProvider()?.StartMotionByRef(motionRef, MotionPriority.PriorityForce, playSound: false) is not null;
}
