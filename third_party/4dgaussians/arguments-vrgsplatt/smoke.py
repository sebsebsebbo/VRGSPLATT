# Quick end-to-end check (about a minute): same model, very few iterations.
_base_ = './default.py'
OptimizationParams = dict(
    iterations = 300,
    coarse_iterations = 150,
    densify_until_iter = 200,
)
